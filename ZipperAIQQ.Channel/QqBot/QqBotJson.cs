using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ZipperAIQQ.Channel.QqBot;

/// <summary>
/// 官方报文里那些"要容忍"的取值动作（null / 类型不符 / 数字写成字符串都不该炸）。
/// </summary>
/// <remarks>
/// 为什么不复用 NapCat 的私有 helper：那是 OneBot 的口径（数字 id 全给字符串），
/// 官方是同名不同型（<c>expires_in</c> 实测是数字，别处又见过字符串）—— 各自贴着各自的实测写更安全。
/// </remarks>
internal static class QqBotJson
{
    /// <summary>取字符串；缺失 / 空白 / 类型不符返回 <c>null</c>。</summary>
    public static string? ReadOptional(JsonNode? node, string name)
    {
        var value = node is JsonObject obj ? obj[name] : null;

        if (value is null)
        {
            return null;
        }

        return value is JsonValue json
            && json.TryGetValue<string>(out var text)
            && !string.IsNullOrWhiteSpace(text)
                ? text
                : null;
    }

    /// <summary>取整数（数字或数字字符串都认）；缺失 / 解析失败返回 <c>null</c>。</summary>
    public static int? ReadInt(JsonNode? node, string name) => (int?)ReadLong(node, name);

    /// <summary>取长整数（数字或数字字符串都认）。</summary>
    public static long? ReadLong(JsonNode? node, string name)
    {
        var value = node is JsonObject obj ? obj[name] : null;
        if (value is not JsonValue json)
        {
            return null;
        }

        if (json.TryGetValue<long>(out var number))
        {
            return number;
        }

        return json.TryGetValue<string>(out var text)
            && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                ? parsed
                : null;
    }

    /// <summary>取布尔；缺失 / 解析失败按 <c>false</c>。</summary>
    public static bool ReadBool(JsonNode? node, string name)
    {
        var value = node is JsonObject obj ? obj[name] : null;
        if (value is not JsonValue json)
        {
            return false;
        }

        if (json.TryGetValue<bool>(out var flag))
        {
            return flag;
        }

        return json.TryGetValue<string>(out var text)
            && bool.TryParse(text, out var parsed)
            && parsed;
    }

    /// <summary>取「秒数」字段（整数 / 浮点 / 数字字符串都能忍）。</summary>
    public static int TryReadSeconds(JsonNode? node, string name)
    {
        var value = node is JsonObject obj ? obj[name] : null;
        if (value is not JsonValue json)
        {
            return 0;
        }

        if (json.TryGetValue<int>(out var seconds))
        {
            return seconds;
        }

        if (json.TryGetValue<double>(out var fractional))
        {
            return (int)fractional;
        }

        return json.TryGetValue<string>(out var text)
            && double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
                ? (int)parsed
                : 0;
    }

    /// <summary>
    /// 从错误响应体里挖出平台错误码（<c>code</c> / <c>err_code</c>）。
    /// </summary>
    public static int? TryReadApiCode(string? body)
    {
        if (string.IsNullOrWhiteSpace(body))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(body);
            return ReadInt(node, "code") ?? ReadInt(node, "err_code");
        }
        catch (JsonException)
        {
            // 有些失败（网关 404）回的是 HTML / 空体 —— 解析不了不能把原异常换成另一个异常
            return null;
        }
    }
}
