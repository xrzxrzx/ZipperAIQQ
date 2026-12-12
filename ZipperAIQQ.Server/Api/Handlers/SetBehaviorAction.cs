using System.Text.Json;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Dto;
using ZipperAIQQ.Storage.Config;
using ZipperAIQQ.Storage.Settings;

namespace ZipperAIQQ.Server.Api.Handlers;

/// <summary>
/// 写入行为设置（第 14 项）：回复模式 + 通知响应开关。
/// </summary>
/// <remarks>
/// <para>
/// payload：<c>{ "platform": "qqbot", "replyMode": "jev", "notice": { "Poke": true } }</c>，都可省略
/// （<c>platform</c> 缺省 = 现役 QQ 平台 <c>qqbot</c>）。
/// 未知的通知类型 / 未知平台直接拒绝 —— 静默忽略会让人以为"设置成功了"，
/// 静默落到错的平台上更糟（改的是这一端，生效的是另一端）。
/// </para>
/// <para>
/// **S3-D（决策六）起按平台写键**：<c>notice.reply:{platform}:{type}</c>（见
/// <see cref="GetBehaviorAction.NoticeKey"/>）。**只写现役键**：不镜像老键、也不双写上一代平台键
/// —— 旧键只走读回退（见 <see cref="GetBehaviorAction.PreviousChannelNoticeKey"/>），
/// 这样"用户已经配过的旧值"既读得出来、也不会被一次保存覆盖掉（B7 回归的修法）。
/// </para>
/// <para>
/// ⚠️ 平台段跟着 <see cref="NoticeCatalog.QqPlatform"/> 走，B6 之后是 <c>qqbot</c>：
/// 传 <c>"platform": "qq"</c>（上一条通道）会被当作**未知平台**拒绝并明确报错，
/// 不再像以前那样"写进去但永远读不到"。
/// </para>
/// <para>
/// 通知开关接受两种入参形态（老形态保持不变，新形态为了"一次提交多平台"）：
/// <list type="bullet">
/// <item><c>"notice": { "Poke": true, "GroupBan": { "enabled": false, "platform": "douyin" } }</c></item>
/// <item><c>"notices": [ { "type": "Poke", "enabled": true, "platform": "douyin" } ]</c></item>
/// </list>
/// 单项自带 <c>platform</c> 时**以单项为准**，否则用顶层 <c>platform</c>。
/// </para>
/// </remarks>
public sealed class SetBehaviorAction : IApiAction
{
    private const string Actor = "http-client";

    private readonly IRuntimeSettingsStore _settings;
    private readonly IConfigStore _configs;

    public SetBehaviorAction(IRuntimeSettingsStore settings, IConfigStore configs)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentNullException.ThrowIfNull(configs);

        _settings = settings;
        _configs = configs;
    }

    public string Name => "setBehavior";

    public async Task<object?> HandleAsync(JsonElement payload, CancellationToken ct)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            throw new ApiException(ApiResponse.BadRequest, "payload 必须是对象。");
        }

        var platform = GetBehaviorAction.NormalizePlatform(PayloadReader.GetString(payload, "platform"));
        if (!GetBehaviorAction.IsKnownPlatform(platform))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                $"未知平台：{platform}。可选：{string.Join(" / ", GetBehaviorAction.KnownPlatforms)}");
        }

        var changed = new List<string>();

        // 先只校验、不落库：通知项后面还有一个校验，提前写 replyMode 会留下"半套状态"
        string? pendingReplyMode = null;
        if (payload.TryGetProperty("replyMode", out var modeElement))
        {
            var mode = modeElement.ValueKind == JsonValueKind.String
                ? modeElement.GetString()?.Trim().ToLowerInvariant()
                : null;

            if (mode is null || !GetBehaviorAction.ReplyModes.Contains(mode))
            {
                throw new ApiException(
                    ApiResponse.BadRequest,
                    $"不支持的回复模式：{mode}。可选：{string.Join(" / ", GetBehaviorAction.ReplyModes)}");
            }

            pendingReplyMode = mode;
        }

        // 先把要写的全部校验完（类型 / 平台 / 值），再统一落库：避免"半套状态"
        var pending = new List<(string Platform, NoticeType Type, bool Enabled)>();

        if (payload.TryGetProperty("notice", out var noticeElement))
        {
            if (noticeElement.ValueKind != JsonValueKind.Object)
            {
                throw new ApiException(
                    ApiResponse.BadRequest, "notice 必须是 { 类型: true/false } 或 { 类型: { enabled, platform } } 对象。");
            }

            foreach (var item in noticeElement.EnumerateObject())
            {
                var type = ParseNoticeType(item.Name);

                switch (item.Value.ValueKind)
                {
                    case JsonValueKind.True or JsonValueKind.False:
                        pending.Add((platform, type, item.Value.GetBoolean()));
                        break;

                    case JsonValueKind.Object:
                        pending.Add((
                            ResolvePlatform(item.Value, platform, item.Name),
                            type,
                            ReadEnabled(item.Value, item.Name)));
                        break;

                    default:
                        throw new ApiException(
                            ApiResponse.BadRequest,
                            $"{item.Name} 必须是 true / false，或 {{ enabled, platform }} 对象。");
                }
            }
        }

        if (payload.TryGetProperty("notices", out var noticesElement))
        {
            if (noticesElement.ValueKind != JsonValueKind.Array)
            {
                throw new ApiException(
                    ApiResponse.BadRequest,
                    "notices 必须是 [ { type, enabled, platform } ] 数组（platform 可省略）。");
            }

            foreach (var item in noticesElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                {
                    throw new ApiException(
                        ApiResponse.BadRequest, "notices 数组的每一项都必须是 { type, enabled, platform } 对象。");
                }

                var rawType = PayloadReader.GetString(item, "type");
                if (string.IsNullOrWhiteSpace(rawType))
                {
                    throw new ApiException(
                        ApiResponse.BadRequest, "notices 数组的每一项都要有 type（字符串）。");
                }

                pending.Add((
                    ResolvePlatform(item, platform, rawType),
                    ParseNoticeType(rawType),
                    ReadEnabled(item, rawType)));
            }
        }

        // 全部校验完再写，避免半套状态
        if (pendingReplyMode is not null)
        {
            await _settings.SetAsync("replymode.default", pendingReplyMode, ct).ConfigureAwait(false);
            changed.Add($"replyMode={pendingReplyMode}");
        }

        foreach (var (itemPlatform, type, enabled) in pending)
        {
            await Notices.NoticeSettings
                .WriteAsync(_settings, itemPlatform, type, enabled, ct)
                .ConfigureAwait(false);

            changed.Add($"{Notices.NoticeSettings.Key(itemPlatform, type)}={(enabled ? "1" : "0")}");
        }

        if (changed.Count == 0)
        {
            throw new ApiException(ApiResponse.BadRequest, "没有可写入的字段（replyMode / notice / notices 至少给一个）。");
        }

        await _configs
            .AppendAuditAsync("setBehavior", Actor, string.Join(",", changed), ct)
            .ConfigureAwait(false);

        return new { updated = changed.Count, changed, platform };
    }

    /// <summary>解析通知类型；不在可配置范围内就 400。</summary>
    private static NoticeType ParseNoticeType(string raw)
    {
        if (!Enum.TryParse<NoticeType>(raw, ignoreCase: true, out var type) ||
            !GetBehaviorAction.ReplyableNotices.Contains(type))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                $"不支持的通知类型：{raw}。可选：{string.Join(" / ", GetBehaviorAction.ReplyableNotices)}");
        }

        return type;
    }

    /// <summary>取单项的平台：自带就用自带的（校验必须是已知平台），否则用顶层平台。</summary>
    private static string ResolvePlatform(JsonElement item, string fallback, string field)
    {
        var raw = PayloadReader.GetString(item, "platform");
        if (string.IsNullOrWhiteSpace(raw))
        {
            return fallback;
        }

        var platform = GetBehaviorAction.NormalizePlatform(raw);
        if (!GetBehaviorAction.IsKnownPlatform(platform))
        {
            throw new ApiException(
                ApiResponse.BadRequest,
                $"{field} 的平台未知：{platform}。可选：{string.Join(" / ", GetBehaviorAction.KnownPlatforms)}");
        }

        return platform;
    }

    /// <summary>取单项的开关值（必须是 true / false）。</summary>
    private static bool ReadEnabled(JsonElement item, string field)
    {
        if (!item.TryGetProperty("enabled", out var value) ||
            value.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
        {
            throw new ApiException(ApiResponse.BadRequest, $"{field} 的 enabled 必须是 true 或 false。");
        }

        return value.GetBoolean();
    }
}
