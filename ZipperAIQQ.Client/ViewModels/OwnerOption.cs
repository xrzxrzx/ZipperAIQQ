using ZipperAIQQ.Client.Dto;

namespace ZipperAIQQ.Client.ViewModels;

/// <summary>
/// 主人下拉的一项 = **一个私聊会话**（B8）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么不再"搜好友昵称"：B6 之后 QQ 走官方平台，**官方平台没有好友列表接口**
/// （B0 实测 <c>/v2/friends</c> 等 6 条路径全 404，只有 FRIEND_ADD / FRIEND_DEL 事件），
/// 好友候选恒为空 —— 于是主人明明已经绑好（服务端 <c>getOwner</c> 查得到 openid），
/// 界面上那栏却是空的、也搜不出任何人，看着像"没配"。
/// 改成从 <c>listSessions</c> 的私聊会话里选：数据源是本地消息库，一定有东西可选。
/// </para>
/// <para>
/// <see cref="ChatId"/> 就是 openid（保存时作为 <c>setOwner</c> 的 <c>userId</c>）；
/// 界面上只显示**打码值** —— 32 位 openid 完整展示会挤爆下拉，
/// 而"能看到一半"已经够人工比对（口径与服务端 <c>QqBotOwnerBinding.Mask</c> 一致）。
/// </para>
/// </remarks>
public sealed class OwnerOption
{
    /// <summary>当前主人不在私聊列表里时，占位行的显示名。</summary>
    public const string MissingOwnerDisplay = "（当前主人 · 不在私聊列表）";

    /// <summary>服务端显示名的分隔符（<c>{平台标签} · {昵称}</c>，见 <c>SessionNameResolver.BuildDisplay</c>）。</summary>
    private const string NameSeparator = " · ";

    /// <summary>私聊会话的平台内 ID（QQ 官方平台 = openid）——保存时作为 <c>setOwner.userId</c>。</summary>
    public string ChatId { get; init; } = string.Empty;

    /// <summary>下拉主行：显示名；解析不出昵称时退回「私聊 · 打码 openid」。</summary>
    public string Display { get; init; } = string.Empty;

    /// <summary>下拉副行：打码 openid + 消息条数 + 最后消息时间。</summary>
    public string Detail { get; init; } = string.Empty;

    /// <summary>保存时带给 <c>setOwner</c> 的昵称（服务端只拿它做显示）。</summary>
    public string Nickname { get; init; } = string.Empty;

    /// <summary>内容一致就不重建集合，免得下拉闪一下、选中项被重置。</summary>
    public bool SameAs(OwnerOption? other) =>
        other is not null
        && string.Equals(ChatId, other.ChatId, StringComparison.Ordinal)
        && string.Equals(Display, other.Display, StringComparison.Ordinal)
        && string.Equals(Detail, other.Detail, StringComparison.Ordinal)
        && string.Equals(Nickname, other.Nickname, StringComparison.Ordinal);

    /// <summary>
    /// 用会话列表拼出下拉候选：**只取当前平台的私聊**，按最后消息时间倒序。
    /// </summary>
    /// <param name="sessions"><c>listSessions</c> 的裸数组；<c>null</c> 视同空（读失败时调用方会自己提示）。</param>
    /// <param name="platform">当前选中的平台码。</param>
    /// <param name="ownerId">服务端回显的当前主人（可能不在列表里）。</param>
    /// <param name="ownerName">服务端回显的当前主人昵称（拿不到就空串）。</param>
    /// <remarks>
    /// 已配主人但那个会话没在列表里（历史会话被清理 / 主人从没发过消息）时，
    /// **补一条占位行并选中它** —— 思路同 <see cref="PlatformCatalog"/> 的 <c>Labels</c>：
    /// 历史数据仍然要能显示出来，不能因为数据源里没有就让人以为"主人没配"。
    /// </remarks>
    public static List<OwnerOption> Build(
        IReadOnlyList<SessionDto>? sessions,
        string platform,
        string? ownerId,
        string? ownerName)
    {
        var code = platform?.Trim() ?? string.Empty;
        var owner = ownerId?.Trim() ?? string.Empty;
        var ownerDisplayName = ownerName?.Trim() ?? string.Empty;
        var options = new List<OwnerOption>();
        var ownerListed = false;

        foreach (var session in (sessions ?? [])
                     .Where(s => IsPrivateChatOf(s, code))
                     .OrderByDescending(s => s.LastMessageAt))
        {
            var parsed = TryParseSessionId(session.SessionId);
            if (parsed is null)
            {
                continue;   // IsPrivateChatOf 已经挡掉格式不对的，这里只是防御
            }

            var chatId = parsed.Value.ChatId;
            var isOwner = owner.Length > 0 && string.Equals(chatId, owner, StringComparison.Ordinal);
            ownerListed |= isOwner;

            var masked = Mask(chatId);
            var nickname = ResolveNickname(session);

            options.Add(new OwnerOption
            {
                ChatId = chatId,
                Display = nickname.Length > 0
                    ? (isOwner ? $"{session.DisplayName.Trim()}（当前主人）" : session.DisplayName.Trim())
                    : (isOwner ? $"私聊 · {masked}（当前主人）" : $"私聊 · {masked}"),
                Detail = BuildDetail(masked, session),
                // 昵称解析不出时：是主人就沿用服务端回显的昵称，别让「保存」把它抹成空串
                Nickname = nickname.Length > 0
                    ? nickname
                    : (isOwner ? ownerDisplayName : string.Empty),
            });
        }

        if (owner.Length > 0 && !ownerListed)
        {
            options.Insert(0, new OwnerOption
            {
                ChatId = owner,
                Display = MissingOwnerDisplay,
                Detail = ownerDisplayName.Length > 0
                    ? $"{Mask(owner)} · {ownerDisplayName}"
                    : Mask(owner),
                // 原样带回去：setOwner 会用新昵称**覆盖**旧值，留空等于把显示名抹掉
                Nickname = ownerDisplayName,
            });
        }

        return options;
    }

    /// <summary>
    /// 会话 → 昵称；**解析不出就返回空串**（服务端拿不到昵称时 displayName 会等于 sessionId）。
    /// </summary>
    private static string ResolveNickname(SessionDto session)
    {
        var text = session.DisplayName?.Trim() ?? string.Empty;
        if (text.Length == 0 || string.Equals(text, session.SessionId, StringComparison.Ordinal))
        {
            return string.Empty;
        }

        var separator = text.IndexOf(NameSeparator, StringComparison.Ordinal);
        if (separator < 0)
        {
            return text;
        }

        var nickname = text[(separator + NameSeparator.Length)..].Trim();
        return nickname.Length > 0 ? nickname : text;
    }

    private static string BuildDetail(string masked, SessionDto session)
    {
        var parts = new List<string> { masked };
        if (session.MessageCount > 0)
        {
            parts.Add($"{session.MessageCount} 条消息");
        }

        if (session.LastMessageAt > 0)
        {
            parts.Add($"最近 {session.LastMessageText}");
        }

        return string.Join(NameSeparator, parts);
    }

    /// <summary>
    /// 是不是「当前平台的私聊」：<c>chatType == 0</c> 且会话 ID 平台段后是 <c>p</c>。
    /// </summary>
    /// <remarks>
    /// 平台**以会话 ID 为准**：服务端的 <c>platform</c> 字段就是解析它的结果
    /// （<c>ListSessionsAction</c>），两处不一致时以能取到 <c>ChatId</c> 的那份为准。
    /// </remarks>
    private static bool IsPrivateChatOf(SessionDto session, string platform)
    {
        if (session.ChatType != 0)
        {
            return false;      // 1 = 群聊
        }

        var parsed = TryParseSessionId(session.SessionId);
        return parsed is not null
            && !parsed.Value.IsGroup
            && string.Equals(parsed.Value.Platform, platform, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 解析会话 ID <c>{platform}:{p|g}{id}</c>；格式不对返回 <c>null</c>。
    /// </summary>
    /// <remarks>与服务端 <c>SessionIds.Parse</c> 同口径（客户端不引服务端程序集，只能各存一份）。</remarks>
    private static (string Platform, bool IsGroup, string ChatId)? TryParseSessionId(string? sessionId)
    {
        if (string.IsNullOrWhiteSpace(sessionId))
        {
            return null;
        }

        var colon = sessionId.IndexOf(':');
        if (colon <= 0 || colon >= sessionId.Length - 2)
        {
            return null;
        }

        var prefix = sessionId[colon + 1];
        if (prefix is not ('p' or 'g'))
        {
            return null;
        }

        return (sessionId[..colon], prefix == 'g', sessionId[(colon + 2)..]);
    }

    /// <summary>打码 openid / appId：≤8 位全遮，否则留前 4 + 后 4（口径同服务端 <c>QqBotOwnerBinding.Mask</c>）。</summary>
    private static string Mask(string? value)
    {
        var text = value?.Trim() ?? string.Empty;
        return text.Length <= 8 ? "****" : $"{text[..4]}…{text[^4..]}";
    }
}
