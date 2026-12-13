using ZipperAIQQ.Agent.Security;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Agent.Tools;

/// <summary>
/// 会话引用解析（<c>{平台}:p&lt;id&gt;</c> / <c>{平台}:g&lt;id&gt;</c>）。
/// </summary>
/// <remarks>
/// <para>
/// 与 <c>listSessions</c> / <c>getMessages</c> 的 sessionId 完全一致（<see cref="ChatRef.SessionId"/> 的口径），
/// 定时任务、跨会话发送都用这一套，避免出现"另一套 ID 格式"。
/// </para>
/// <para>
/// 实例：<c>qq:p10001</c>（NapCat 私聊）、<c>qq:g123456</c>（NapCat 群）、
/// <c>qqbot:p3F739E1F2C733620681C1483CFBC9B04</c>（官方私聊，openid）、
/// <c>qqbot:g0123456789ABCDEF0123456789ABCDEF</c>（官方群，group_openid）、
/// <c>douyin:pMS4wLjABAAAA…</c>（抖音 uid）。
/// </para>
/// <para>
/// ⚠️ **号码部分不能按"纯数字"一刀切**：QQ 号/群号是纯数字，但官方平台的 openid 是 32 位十六进制串
/// （含 A–F），抖音 uid 是 base64 风格长串。所以格式校验按平台分档，**任何按长度的校验都不做**
/// （openid 长度比 QQ 号长，写死长度就是给未来的自己埋坑）。
/// </para>
/// <para>
/// 平台前缀是**白名单**（<c>qq</c> / <c>qqbot</c> / <c>douyin</c>，另加当前通道自己的平台 —— 例如邮件的
/// <c>mail</c>）。白名单之外的前缀一律报错，并在文案里列出可用前缀，免得使用者靠猜。
/// </para>
/// </remarks>
public static class SessionRefParser
{
    /// <summary>可用的平台前缀（**唯一出处是 <see cref="ToolPlatforms"/>**，这里不写字面量）。</summary>
    private static readonly string[] KnownPlatforms =
    [
        ToolPlatforms.QqId,
        ToolPlatforms.QqBotId,
        ToolPlatforms.DouyinId,
    ];

    /// <summary>报错文案里给用户看的可用前缀列表。</summary>
    private static readonly string KnownPlatformsText = string.Join(" / ", KnownPlatforms);

    public static bool TryParse(
        string? raw,
        string defaultPlatform,
        out ChatRef chat,
        out string? error)
    {
        chat = null!;
        error = null;

        var defaultId = string.IsNullOrWhiteSpace(defaultPlatform)
            ? null
            : defaultPlatform.Trim().ToLowerInvariant();

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = $"会话 ID 不能为空。格式：`{KnownPlatformsText}:p<id>` 或 `:g<id>`（p=私聊，g=群）。";
            return false;
        }

        var text = raw.Trim();
        var colon = text.IndexOf(':');
        if (colon <= 0 || colon == text.Length - 1)
        {
            error = $"看不懂会话 ID「{raw}」。格式：`{KnownPlatformsText}:p<id>` 或 `:g<id>`（p=私聊，g=群）。";
            return false;
        }

        // 平台标识统一小写落库：SessionId 是字符串比较的，大小写混着来会造出"同一个会话两个键"
        var platform = text[..colon].Trim().ToLowerInvariant();
        var rest = text[(colon + 1)..].Trim();

        // 白名单之外的平台只接受"当前通道自己"（例如邮件的 mail）：
        // 这是旧口径（非 qq 必须等于当前通道）的保留，避免凭空造出通道发不进去的会话。
        if (!IsKnownPlatform(platform) && !string.Equals(platform, defaultId, StringComparison.Ordinal))
        {
            error = defaultId is null
                ? $"平台「{platform}」不认识。可用平台：{KnownPlatformsText}。"
                : $"平台「{platform}」不认识。可用平台：{KnownPlatformsText}（或当前通道 {defaultId}）。";
            return false;
        }

        if (rest.Length < 2 || char.ToLowerInvariant(rest[0]) is not ('p' or 'g'))
        {
            error = $"会话 ID「{raw}」缺少类型前缀（p=私聊，g=群）。";
            return false;
        }

        var kind = char.ToLowerInvariant(rest[0]);
        var id = rest[1..];
        if (id.Length == 0)
        {
            error = $"会话 ID「{raw}」缺少号码部分。";
            return false;
        }

        if (!IsValidId(platform, id))
        {
            error = string.Equals(platform, ToolPlatforms.QqId, StringComparison.Ordinal)
                ? $"会话 ID「{raw}」里的号码不是纯数字。"
                : $"会话 ID「{raw}」的 id 含非法字符（只允许字母、数字、下划线和连字符）。";
            return false;
        }

        chat = new ChatRef
        {
            Platform = platform,
            Type = kind == 'p' ? ChatType.Private : ChatType.Group,
            Id = id,
        };

        return true;
    }

    private static bool IsKnownPlatform(string platform) =>
        KnownPlatforms.Contains(platform, StringComparer.Ordinal);

    /// <summary>
    /// 号码部分的字符集：QQ（QQ 号 / 群号）仍是**纯数字**，其余平台放宽到
    /// 字母 + 数字 + <c>_</c> + <c>-</c>（openid 十六进制、抖音 uid）。
    /// </summary>
    /// <remarks>
    /// <c>qq</c> 保留纯数字是为了不让写错的 QQ 号（<c>qq:p12a</c>）悄悄变成另一个会话；
    /// 别的平台没有"纯数字"这个前提，硬套只会把合法 id 拒掉（旧版就是因此在抖音上被绕开的）。
    /// </remarks>
    private static bool IsValidId(string platform, string id) =>
        string.Equals(platform, ToolPlatforms.QqId, StringComparison.Ordinal)
            ? id.All(char.IsAsciiDigit)
            : id.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-');
}
