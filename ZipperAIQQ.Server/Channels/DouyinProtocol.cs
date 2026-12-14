using System.Text.Json;
using System.Text.Json.Nodes;
using ZipperAIQQ.Channel;
using ZipperAIQQ.Channel.Models;
using ZipperAIQQ.Server.Douyin;
using ZipperAIQQ.Server.Media;

namespace ZipperAIQQ.Server.Channels;

/// <summary>
/// 抖音帧的解析与序列化（**纯函数、无副作用**）。
/// </summary>
/// <remarks>
/// <para>
/// 和已归档的 OneBot 映射器同一定位：只做协议翻译。区别是这里多一个方向（出站序列化），
/// 因为抖音的出站帧要拼 <c>segments</c> 并支持超长文本分段。
/// </para>
/// <para>
/// ⚠️ **不抛异常**：畸形帧 / 缺字段 / 未知类型一律返回 <c>null</c>，
/// 由 <see cref="DouyinChannel"/> 记 Warning —— 一条坏帧不能打断整条接收流（设计 §9 必测项）。
/// </para>
/// <para>
/// 入站形状**两种都收**：设计 §4.1 的 douyin-im 原生形状（<c>type</c> / <c>threadId</c> /
/// <c>content.kind</c> / <c>mentions</c> / <c>referenceInfo</c>）与 §3.3 示例的
/// 已翻译形状（<c>session</c> / <c>chatType</c> / <c>segments</c>）。
/// 取舍理由：§3.3 是契约样例、§4.1 是映射表，两边都能自圆其说；
/// 收两种形状的成本远低于上线时发现 sidecar 选了另一种。
/// </para>
/// </remarks>
public static partial class DouyinProtocol
{
    /// <summary>协议版本（与 <c>hello</c> 帧里 sidecar 声明的版本比对用）。</summary>
    public const string Version = "1";

    /// <summary>入站消息缺发送者 uid 时的占位（与 NapCat 的 <c>unknown</c> 口径一致）。</summary>
    private const string UnknownUser = "unknown";
}
