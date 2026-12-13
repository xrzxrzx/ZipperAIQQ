using System.Text.RegularExpressions;
using ZipperAIQQ.Channel.Models;

namespace ZipperAIQQ.Agent;

/// <summary>
/// 把模型输出的**纯文本**变成消息段：解析图库标记，并支持按空行分条。
/// </summary>
/// <remarks>
/// <para>
/// ① <c>send_message</c> 工具（正常路径）与 ② 兜底/降级发送（§8.3 的降级路径）
/// <b>必须共用同一套解析</b>。
/// </para>
/// <para>
/// 兜底曾经自己拼 <c>TextSegment</c>，结果是「<c>[表情:得意]</c> 变成字面量」+
/// 「几句话被 <c>\n\n</c> 塞进同一条消息」—— M1-D 的 30 轮实测就是照出来的。
/// 两条路径各写一份解析，这类偏差会一直复发。
/// </para>
/// <para>
/// <b>表情表已废弃（2026-12-13）</b>：QQ 官方机器人既发不好、也理解不了 QQ 系统表情，
/// 所以 <c>[表情:名字]</c> 不再是"QQ 表情 id"，而是 <c>[图:名字]</c> 的**历史别名** ——
/// 历史消息与历史提示词里还有它，解析不动它，只是查到图库里同名的图就发那张图。
/// </para>
/// </remarks>
public static class MessageContentParser
{
    /// <summary>
    /// 匹配 <c>[图:名字]</c>、旧别名 <c>[表情:名字]</c>、或裸写的 <c>[名字]</c>（后者更自然，模型经常这么写）。
    /// </summary>
    /// <remarks>
    /// 裸写时**只有能在图库里查到的名字才转换** ——
    /// 否则 <c>[图片]</c> / <c>[链接]</c> 这类普通方括号会被误伤。
    /// </remarks>
    private static readonly Regex ImageToken = new(
        @"\[(?:(?<kind>图|表情):)?(?<name>[^\]]+)\]", RegexOptions.Compiled);

    /// <summary>空行（含空白行）。只切空行，不切单换行。</summary>
    private static readonly Regex BlankLine = new(@"\r?\n\s*\r?\n", RegexOptions.Compiled);

    /// <summary>
    /// 把文本解析成真实消息段（不需要"为什么没解析出来"时用这个重载）。
    /// </summary>
    public static List<MessageSegment> Parse(string text, Func<string, string?> resolveImage) =>
        Parse(text, resolveImage, out _);

    /// <summary>
    /// 把文本解析成真实消息段，并说明「显式标记为什么没变成图」。
    /// </summary>
    /// <param name="text">模型输出的文本。</param>
    /// <param name="resolveImage">名字 → 图库里的绝对路径（查不到返回 <c>null</c>）。</param>
    /// <param name="skipReason">
    /// 查不到的显式标记的可读原因（没有则 <c>null</c>）。上层把它拼进工具返回，
    /// 模型才知道"是图库里没有这张图"，而不是照着原样再发一遍。
    /// </param>
    /// <remarks>
    /// <para>
    /// 裸写的 <c>[xxx]</c> 查不到时**原样保留为文本**（可能只是普通方括号）；
    /// 显式的 <c>[图:xxx]</c> / <c>[表情:xxx]</c> 查不到则丢弃标记 —— 标记是"想发这张图"的意图，
    /// 把 <c>[图:名字]</c> 原文当话发出去是更严重的错误（BUG-9 生产实测）。
    /// </para>
    /// <para>
    /// 整条消息**只有**显式标记、且全都查不到时返回**空列表**，由上层（工具 / 降级代发）
    /// 跳过这一条并把 <paramref name="skipReason"/> 告诉模型。
    /// </para>
    /// </remarks>
    public static List<MessageSegment> Parse(
        string text, Func<string, string?> resolveImage, out string? skipReason)
    {
        ArgumentNullException.ThrowIfNull(resolveImage);

        skipReason = null;

        if (string.IsNullOrEmpty(text))
        {
            return [];
        }

        var result = new List<MessageSegment>();
        var pos = 0;

        // 记录了「显式标记了图名、但图库里查不到」的那些名字。
        // 用来区分"确实没东西可发"与"老路径（空串 / 纯空白 / 纯方括号）"。
        var missing = new List<string>();

        foreach (Match m in ImageToken.Matches(text))
        {
            if (m.Index > pos)
            {
                result.Add(new TextSegment(text[pos..m.Index]));
            }

            var name = m.Groups["name"].Value.Trim();
            var kind = m.Groups["kind"].Success ? m.Groups["kind"].Value : null;

            // [表情包:摘要|emoji=123] —— 模型原样复制就能发回同一张表情包
            if (kind is null && name.StartsWith("表情包:", StringComparison.Ordinal))
            {
                var body = name["表情包:".Length..];
                var summary = body;
                string? emojiId = null;

                var sep = body.LastIndexOf("|emoji=", StringComparison.Ordinal);
                if (sep >= 0)
                {
                    summary = body[..sep];
                    emojiId = body[(sep + "|emoji=".Length)..].Trim();
                }

                if (!string.IsNullOrEmpty(emojiId))
                {
                    result.Add(new MfaceSegment(emojiId, null, summary));
                }
                else
                {
                    // 没有 id 发不出去 —— 说清楚，别静默丢掉
                    result.Add(new TextSegment($"[表情包:{summary}（没有 id 发不出去）]"));
                }

                pos = m.Index + m.Length;
                continue;
            }

            var path = resolveImage(name);

            if (path is not null)
            {
                // 出站图：本地绝对路径交给通道自己上传（历史上面板里的 custom 表情就是这条路）
                result.Add(new ImageSegment(null, path));
            }
            else if (kind is not null)
            {
                // 显式写了 [图:xxx]/[表情:xxx] 却没这张图 → 丢掉标记（绝不把字面量发出去）
                missing.Add(name);
            }
            else
            {
                // 裸写的 [xxx] 可能是普通方括号（[重要] / [1]），原样保留更安全
                result.Add(new TextSegment(m.Value));
            }

            pos = m.Index + m.Length;
        }

        if (pos < text.Length)
        {
            result.Add(new TextSegment(text[pos..]));
        }

        if (missing.Count > 0)
        {
            skipReason = "图库里没有这张图：" + string.Join("、", missing.Distinct());
        }

        if (result.Count > 0)
        {
            return result;
        }

        // 只有标记、且标记全被丢掉 → 一个段都不剩。
        // 这里**绝不能**把原文整段回吐当文本 —— 那等于把 `[表情:猫猫得意]` 当着主人的面发出去
        // （BUG-9 生产实测：服务端库里就有这种正文）。
        // 宁可这条发不出去、由上层把原因告诉模型，也不能把标记原文当话发出去。
        if (missing.Count > 0)
        {
            return [];
        }

        // 空串 / 纯空白等老路径行为不变：仍然是原文一个文本段（上层据此判断有没有内容可发）。
        return [new TextSegment(text)];
    }

    /// <summary>
    /// 按**空行**把文本切成多条消息（降级路径用）。
    /// </summary>
    /// <remarks>
    /// <para>
    /// 只切空行、不切单换行：模型常把一句话拆成两行写，那是排版不是"另一条消息"。
    /// <b>空行才是它「我要分两条发」的信号</b>。
    /// </para>
    /// <para>
    /// 超过 <paramref name="maxCount"/> 的部分<b>合并进最后一条</b>，不直接丢弃 ——
    /// 宁可少分几条，也不能让模型说过的话凭空消失。
    /// </para>
    /// </remarks>
    public static IReadOnlyList<string> SplitByBlankLine(string text, int maxCount)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var cap = Math.Max(1, maxCount);
        var parts = BlankLine.Split(text)
            .Select(p => p.Trim())
            .Where(p => p.Length > 0)
            .ToList();

        if (parts.Count == 0)
        {
            return [text.Trim()];
        }

        if (parts.Count <= cap)
        {
            return parts;
        }

        var head = parts.Take(cap - 1).ToList();
        head.Add(string.Join("\n\n", parts.Skip(cap - 1)));
        return head;
    }
}
