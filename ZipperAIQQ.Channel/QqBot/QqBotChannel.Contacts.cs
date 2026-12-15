using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using Serilog;
using ZipperAIQQ.Channel.Failures;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Channel.Reliability;
using ZipperAIQQ.Channel.QqBot.Dto;
using ZipperAIQQ.Transport;
using ZipperAIQQ.Transport.Client;

namespace ZipperAIQQ.Channel.QqBot;

public sealed partial class QqBotChannel : IMessageChannel, IContactDirectory, IRecoverableChannel, IPlatformRequestedReconnect, IAsyncDisposable
{
    // ─────────────────────────── IContactDirectory ───────────────────────────

    /// <inheritdoc />
    /// <remarks>官方平台**没有好友列表**（6 条路径实测全 404，只有 FRIEND_ADD/DEL 事件）。</remarks>
    public Task<IReadOnlyList<ContactInfo>> GetFriendsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无好友列表接口（实测 /v2/friends 等 6 条路径全 404），只有 FRIEND_ADD / FRIEND_DEL 事件。");

    /// <inheritdoc />
    /// <remarks>官方平台**没有群列表**接口（只有已知 group_openid 才能查单个群信息）。</remarks>
    public Task<IReadOnlyList<GroupInfo>> GetGroupsAsync(CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无群列表接口：只能对已知 group_openid 查群信息（GET /v2/groups/{id}/info）。");

    /// <inheritdoc />
    public async Task<GroupInfo?> GetGroupAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        var dto = await _api.GetGroupInfoAsync(groupId, ct).ConfigureAwait(false);
        if (dto is null)
        {
            return null;
        }

        // 顺手更新"机器人在该群的身份"（自激过滤要用），失败不影响群信息本身
        await TryRefreshSelfMemberAsync(groupId, ct).ConfigureAwait(false);

        return new GroupInfo(
            GroupId: string.IsNullOrWhiteSpace(dto.GroupOpenId) ? groupId : dto.GroupOpenId!,
            Name: string.IsNullOrWhiteSpace(dto.GroupName) ? groupId : dto.GroupName!,
            MemberCount: dto.GroupMemberNum,
            // 官方群信息里没有"人数上限"字段 —— 0 表示未知，不编一个数
            MaxMemberCount: 0);
    }

    /// <inheritdoc />
    /// <remarks>群成员列表实测 400 不可用（单个成员 / 黑名单同样不可用）。</remarks>
    public Task<IReadOnlyList<GroupMemberInfo>> GetGroupMembersAsync(
        string groupId, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台无群成员列表接口（实测 /v2/groups/{id}/members 返回 400）；放行清单需手工维护。");

    /// <inheritdoc />
    /// <remarks>官方没有"改签名"这个概念。</remarks>
    public Task SetSignatureAsync(string text, CancellationToken ct = default) =>
        throw new NotSupportedException("QQ 官方机器人平台不支持改个性签名（该能力仅 OneBot / NapCat 有）。");

    /// <inheritdoc />
    /// <remarks>官方没有"戳一戳"能力，也没有对应事件。</remarks>
    public Task SendPokeAsync(string userId, string? groupId, CancellationToken ct = default) =>
        throw new NotSupportedException("QQ 官方机器人平台不支持戳一戳（该能力仅 OneBot / NapCat 有）。");

    /// <inheritdoc />
    /// <remarks>
    /// 官方的接口是**固定的 REST 资源**，没有 <c>call_api(action, params)</c> 这种通用入口；
    /// 硬造一个只会把平台概念漏到上层（违反接缝 B）。
    /// </remarks>
    public Task<JsonNode?> InvokeApiAsync(
        string action, JsonObject? parameters, CancellationToken ct = default) =>
        throw new NotSupportedException(
            "QQ 官方平台没有通用 API 入口（无 call_api 概念）；需要的数据请用具体的只读方法查询。");

    // ─────────────────────────── 只读扩展 ───────────────────────────

    /// <summary>
    /// 群机器人状态（<c>bot_state</c>）：机器人在该群的身份 / 主动消息开关 / 全量接收设置。
    /// </summary>
    /// <remarks>
    /// <para>三个判断一次拿到，是"主动消息先查后发"与"全量开关可校验"的落点（B4 会用）。</para>
    /// <para>
    /// ⚠️ 顺手把 <c>member_openid</c> 缓存起来的用途只有两个：出站 @ 与自激过滤。
    /// 它**不进**入站 <see cref="MentionSegment"/>（P0-1：那会让该群的 @ 判定从此失效）。
    /// </para>
    /// </remarks>
    public async Task<QqBotBotStateDto?> GetBotStateAsync(string groupId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(groupId);

        var dto = await _api.GetBotStateAsync(groupId, ct).ConfigureAwait(false);
        if (!string.IsNullOrWhiteSpace(dto?.MemberOpenId))
        {
            _selfMemberOpenIds[groupId] = dto!.MemberOpenId!;
        }

        return dto;
    }

    /// <summary>单个用户的公开信息（<c>username</c> / <c>avatar</c> / 主动消息开关）。</summary>
    public Task<QqBotUserInfoDto?> GetUserInfoAsync(string userOpenId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(userOpenId);
        return _api.GetUserInfoAsync(userOpenId, ct);
    }

    private async Task TryRefreshSelfMemberAsync(string groupId, CancellationToken ct)
    {
        try
        {
            var state = await _api.GetBotStateAsync(groupId, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(state?.MemberOpenId))
            {
                _selfMemberOpenIds[groupId] = state!.MemberOpenId!;
            }
        }
        catch (Exception ex)
        {
            // 查不到只影响自激过滤的"硬判据"，不该让群信息查询失败
            _logger.Debug(ex, "查询 bot_state 失败（群 {GroupId}），自激过滤退回 author.bot 判据", groupId);
        }
    }
}
