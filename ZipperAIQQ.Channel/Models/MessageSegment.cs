namespace ZipperAIQQ.Channel.Models;

using System.Text.Json.Serialization;

/// <summary>
/// 消息内容片段。一条消息由若干片段组成，顺序即呈现顺序。
/// </summary>
/// <remarks>
/// <para>
/// 用「片段列表」而不是「一段纯文本 + 若干附加字段」，是为了让
/// <c>[图片][@某人] 你看这个</c> 这类混排消息保序，且新增类型时不必改外层结构。
/// </para>
/// <para>
/// 多态序列化：写入数据库时片段要整体落 JSON，因此这里声明了派生类型映射。
/// <c>$type</c> 是**存储格式的一部分**，改名会导致历史数据读不出来。
/// </para>
/// </remarks>
[JsonPolymorphic(TypeDiscriminatorPropertyName = "$type")]
[JsonDerivedType(typeof(TextSegment), "text")]
[JsonDerivedType(typeof(MarkdownSegment), "markdown")]
[JsonDerivedType(typeof(ImageSegment), "image")]
[JsonDerivedType(typeof(MentionSegment), "mention")]
[JsonDerivedType(typeof(ReplySegment), "reply")]
[JsonDerivedType(typeof(FaceSegment), "face")]
[JsonDerivedType(typeof(RecordSegment), "record")]
public abstract record MessageSegment;

/// <summary>纯文本。</summary>
public sealed record TextSegment(string Text) : MessageSegment;

/// <summary>
/// Markdown 富文本（G8）。**只有声明了 <see cref="ChannelCapabilities.Markdown"/> 的通道**才会真渲染。
/// </summary>
/// <param name="Text">markdown 源码（<c>**加粗**</c> / 反引号 / 列表…**原样**保留，不在本层解析）。</param>
/// <remarks>
/// <para>
/// 为什么需要这个段：官方通道（<c>qqbot</c>）只有 <c>msg_type=2</c> 才渲染排版，
/// 走 <c>msg_type=0</c> 纯文本时 <c>**状态**</c> 会把两个星号原样显示给用户
/// （B0 实测 + 复检 P2 都记了这条：<c>/status</c>、<c>/help</c> 的记号全变字面量）。
/// </para>
/// <para>
/// <b>降级契约</b>：没有 markdown 能力的通道（NapCat / 抖音）**必须把它当纯文本发** ——
/// 原样文本、不抛异常。星号难看，但消息得送到。
/// </para>
/// <para>
/// <b>存储兼容性（加性）</b>：<c>$type</c> 是存储格式的一部分。新增的 <c>"markdown"</c>
/// 只会出现在**新写入**的数据里，历史数据里没有它，所以老数据读起来一点不受影响。
/// 反过来（新数据被旧版本读）会因未知 <c>$type</c> 反序列化失败 —— 降级就得发新版本，这是单向的。
/// </para>
/// </remarks>
public sealed record MarkdownSegment(string Text) : MessageSegment;

/// <summary>图片。M1 只透传，不做图像理解（见需求 D-4 / U13）。</summary>
public sealed record ImageSegment(string? Url, string? FileId) : MessageSegment;

/// <summary>@ 某人。</summary>
public sealed record MentionSegment(string UserId) : MessageSegment;

/// <summary>对某条消息的引用回复。</summary>
public sealed record ReplySegment(string MessageId) : MessageSegment;

/// <summary>QQ 系统表情（face）。保留原始 id，名称由上层按平台表情表渲染。</summary>
public sealed record FaceSegment(string Id) : MessageSegment;

/// <summary>
/// 语音消息（<c>record</c>）。**转写在通道层完成**（FR-1.5），上层只读 <see cref="Text"/>。
/// </summary>
/// <param name="FileId">平台文件标识（取音频 / 转写都要它）。</param>
/// <param name="Url">音频地址（平台可能不给）。</param>
/// <param name="Text">转写结果；<c>null</c> = 转写不可用或失败。</param>
/// <param name="Transcriber">转写来源（如 <c>napcat</c>），便于排查。</param>
/// <remarks>
/// 为什么保留多态段而不是直接拼进 PlainText：转写可能失败，
/// 上层需要能区分「这是一条语音但没转出来」和「这只是一段文字」。
/// </remarks>
public sealed record RecordSegment(
    string? FileId,
    string? Url,
    string? Text,
    string? Transcriber) : MessageSegment
{
    /// <summary>
    /// 平台给的**本地文件路径**（OneBot 的 <c>record.data.path</c>）。**只用于诊断，不参与转写**。
    /// </summary>
    /// <remarks>
    /// 2026-11-28 用户定「语音不要走本地」：转写主线改成从 <c>record.data.url</c> 下载。
    /// 这个字段留着是为了排障时能直接打开 NapCat 那边的原件听一听 ——
    /// 它是 <c>#!SILK_V3</c>，不是扩展名写的 <c>.amr</c>。
    /// </remarks>
    public string? FilePath { get; init; }

    /// <summary>
    /// 转写**尝试过但没成功**（平台无响应 / QQ 侧转不出文字）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// B00001：<see cref="Text"/> 为 <c>null</c> 有两种完全不同的含义 ——
    /// 「没试」（转写关闭 / 熔断中）与「试了但没拿到」。两者对模型的下一步不一样：
    /// 后者应该追问「语音没听清，再说一次？」，前者只是「我看到你发了条语音」。
    /// </para>
    /// <para>
    /// 用 <c>init</c> 属性而不是加构造参数：位置参数会让所有既有构造点跟着改，
    /// 而这条信息只在转写失败时才用得上。
    /// </para>
    /// </remarks>
    public bool TranscriptionFailed { get; init; }
}

/// <summary>
/// QQ **表情包**（<c>mface</c>）—— 和系统表情（<see cref="FaceSegment"/>）不是一回事。
/// </summary>
/// <param name="EmojiId">表情 id（发送时必需）。</param>
/// <param name="Url">静态图 url（可能为空）。</param>
/// <param name="Summary">摘要文字（"笑哭""猫猫头"这类，平台给的）。</param>
/// <remarks>
/// 之前**只解析不出站**：用户发表情包 AI 看得见，但没能力发回同一张，
/// 只能文字描述"蓝蓝的一坨"。这个类型就是为了补上出站通道。
/// </remarks>
public sealed record MfaceSegment(string? EmojiId, string? Url, string? Summary) : MessageSegment;

