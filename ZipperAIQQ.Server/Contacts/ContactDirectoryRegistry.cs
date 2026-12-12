using ZipperAIQQ.Channel;

namespace ZipperAIQQ.Server.Contacts;

/// <summary>
/// 按平台取联系人目录（决策四第 6 条）。
/// </summary>
/// <remarks>
/// <para>
/// 为什么需要注册表：<c>IContactDirectory</c> 是"这个平台上谁能当主人 / 群有哪些"的数据源，
/// 而每个平台的实现不同（QQ → 官方机器人通道；抖音 → sidecar 的 <c>query.contacts</c>）。
/// 上层（配置页、主人放行范围、平台专用工具）只认平台名，不认实现。
/// </para>
/// <para>
/// <b>B6（2026-12-12）</b>：NapCat 下线，<c>qq</c> 平台**不再出现在表里**（没有通道就没有目录）。
/// 历史 <c>qq:</c> 会话仍是只读数据：取不到目录时各调用方照旧回落原始 id / 跳过，
/// 不会因为"平台不见了"而崩。
/// </para>
/// <para>
/// 取不到时返回 <c>null</c> 而不是抛：新平台还没接入时，配置页应当显示"该平台暂无候选人"，
/// 而不是整页 500；平台专用工具也应当直接不出现。
/// </para>
/// </remarks>
public interface IContactDirectoryRegistry : IPlatformContacts
{
}

/// <summary>
/// 简单实现：构造时给一份"平台 → 目录"的只读映射。
/// </summary>
public sealed class ContactDirectoryRegistry : IContactDirectoryRegistry
{
    private readonly Dictionary<string, IContactDirectory> _byPlatform;

    public ContactDirectoryRegistry(IReadOnlyDictionary<string, IContactDirectory> byPlatform)
    {
        ArgumentNullException.ThrowIfNull(byPlatform);

        _byPlatform = new Dictionary<string, IContactDirectory>(StringComparer.OrdinalIgnoreCase);
        foreach (var (platform, directory) in byPlatform)
        {
            if (string.IsNullOrWhiteSpace(platform) || directory is null)
            {
                continue;
            }

            _byPlatform[platform.Trim()] = directory;
        }
    }

    public IReadOnlyList<string> Platforms => [.. _byPlatform.Keys];

    public IContactDirectory? For(string platform) =>
        string.IsNullOrWhiteSpace(platform) || !_byPlatform.TryGetValue(platform.Trim(), out var directory)
            ? null
            : directory;
}
