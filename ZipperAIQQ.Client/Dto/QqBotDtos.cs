using System.Text.Json.Serialization;

namespace ZipperAIQQ.Client.Dto;

/// <summary>
/// QQ 官方平台的配置状态（<c>getQqBotStatus</c>，只取状态页那张卡需要的几项）。
/// </summary>
/// <remarks>
/// <para>
/// 服务端这个接口远不止这几项（认领流程 / 放行清单 / 配额余量），这里只挑配置卡要用的：
/// **少反序列化几个字段，就少一次"契约改了客户端跟着炸"的机会。** System.Text.Json 默认忽略多余字段。
/// </para>
/// <para>
/// ⚠️ <see cref="AppId"/> 是**打码**的（<c>1020…4567</c>），服务端刻意不回明文 ——
/// 所以它只能用来"认是哪套机器人"，**绝不能**直接塞进输入框再保存回去：
/// 那会把打码串当成 AppID 写进库（一次点保存就废掉一台机器人）。
/// </para>
/// </remarks>
public sealed class QqBotStatusDto
{
    /// <summary>打码后的 AppID（如 <c>1020…4567</c>）；未配置为空串。</summary>
    [JsonPropertyName("appId")]
    public string AppId { get; set; } = string.Empty;

    /// <summary>库里 / 环境变量里有没有 AppSecret（**只有布尔，永不放凭据**）。</summary>
    [JsonPropertyName("hasSecret")]
    public bool HasSecret { get; set; }

    /// <summary>
    /// 凭据来源：<c>db</c>（界面配的）/ <c>env</c>（环境变量 / YAML）/ <c>none</c>。
    /// 旧服务端不返回 → 空串，界面按"未知"处理（不假装是 db）。
    /// </summary>
    [JsonPropertyName("secretSource")]
    public string SecretSource { get; set; } = string.Empty;

    /// <summary>
    /// **运行时真值**：进程里那套凭据齐不齐。
    /// </summary>
    /// <remarks>
    /// 刚在界面保存完、还没重启时，<see cref="SecretSource"/> 已是 <c>db</c> 而这里是旧进程的值 ——
    /// 这个差异正是"需要重启服务端生效"那句话的依据，所以两者都要显示，不能只显示一个。
    /// </remarks>
    [JsonPropertyName("configured")]
    public bool Configured { get; set; }

    /// <summary>通道是否已注册（没接入 / 已接入）。</summary>
    [JsonPropertyName("available")]
    public bool Available { get; set; }

    /// <summary>通道是否已连上（仅 <see cref="Available"/> 为真时有意义）。</summary>
    [JsonPropertyName("connected")]
    public bool Connected { get; set; }
}

/// <summary>保存 QQ 官方平台凭据的结果（<c>setQqBotConfig</c>）。</summary>
/// <remarks>
/// 回显里**永远没有 secret**：只有 <see cref="HasSecret"/>。这是契约，不是遗漏。
/// </remarks>
public sealed class SetQqBotConfigResultDto
{
    /// <summary>落库后的 AppID（明文：它本来就是界面上要显示的东西）。</summary>
    [JsonPropertyName("appId")]
    public string AppId { get; set; } = string.Empty;

    /// <summary>AppSecret 现在有没有（恒 true：没存上的话服务端直接 400 了）。</summary>
    [JsonPropertyName("hasSecret")]
    public bool HasSecret { get; set; }

    /// <summary>生效时机：<c>restart</c> = 重启服务端之后。</summary>
    [JsonPropertyName("effective")]
    public string Effective { get; set; } = "restart";
}
