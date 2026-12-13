using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ZipperAIQQ.Tests.Agent;

/// <summary>
/// 静态守卫：工具 lambda 里**可空参数必须带默认值**，否则它会被当成必填。
/// </summary>
/// <remarks>
/// <para>
/// 为什么要有这条（2026-12-13 生产实证）：<c>search_history</c> 的
/// <c>(string keyword, int? limit, string? from, string? to, CancellationToken ct)</c>
/// 在模型只传 keyword 时抛
/// <c>ArgumentException: missing a value for the required parameter 'from'</c>。
/// 原因是 MEAI 的反射编组只看 <c>ParameterInfo.HasDefaultValue</c>：
/// <c>string?</c> / <c>int?</c> 只是**类型注解**，没有默认值就等于必填。
/// </para>
/// <para>
/// 这条 bug 的恶毒之处在于"编译通过、单测不碰就发现不了、只有模型真的少传参数才炸"。
/// 所以除了行为用例，再加一道源码级扫描：以后谁写成可空不给默认值，CI 直接红。
/// </para>
/// <para>
/// 扫描范围是 <c>AIFunctionFactory.Create(</c> 之后第一个以 <c>(</c> 开头的行（lambda 形参表）。
/// 不做语义分析 —— 这是**成本极低、误报极少**的取舍：真正带默认值的写法一定不会命中。
/// </para>
/// </remarks>
public sealed class ToolParamGuardTests
{
    /// <summary>可空参数名后面直接跟 <c>,</c> 或 <c>)</c>，说明没写 <c>= 默认值</c>。</summary>
    private static readonly Regex NullableWithoutDefault = new(
        @"\b(?:string|int|long|bool|double|decimal)\?\s+(\w+)\s*(?=[,)])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static string RepoRoot([CallerFilePath] string thisFile = "")
    {
        // .../ZipperAIQQ.Tests/Agent/ToolParamGuardTests.cs → 上三级
        var dir = Path.GetDirectoryName(thisFile) ?? string.Empty;
        return Path.GetFullPath(Path.Combine(dir, "..", ".."));
    }

    [Fact]
    public void Tool_lambdas_never_declare_nullable_params_without_default()
    {
        var root = RepoRoot();
        if (!Directory.Exists(Path.Combine(root, "ZipperAIQQ.Agent")))
        {
            return;   // 布局不同（例如打包运行）：这条守卫不适用，别制造假红
        }

        var violations = new List<string>();

        foreach (var project in new[] { "ZipperAIQQ.Agent", "ZipperAIQQ.Server" })
        {
            var dir = Path.Combine(root, project);
            if (!Directory.Exists(dir))
            {
                continue;
            }

            foreach (var file in Directory.EnumerateFiles(dir, "*.cs", SearchOption.AllDirectories))
            {
                if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") ||
                    file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
                {
                    continue;
                }

                var lines = File.ReadAllLines(file);
                for (var i = 0; i < lines.Length; i++)
                {
                    if (!lines[i].Contains("AIFunctionFactory.Create(", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    // 找紧随其后的形参表（跳过方法名行 / 续行）
                    for (var j = i; j < Math.Min(i + 8, lines.Length); j++)
                    {
                        var sig = lines[j].TrimStart();
                        if (!sig.StartsWith('(') && !sig.StartsWith("async (", StringComparison.Ordinal))
                        {
                            continue;
                        }

                        foreach (Match m in NullableWithoutDefault.Matches(sig))
                        {
                            violations.Add(
                                $"{Path.GetRelativePath(root, file)}:{j + 1}: 参数 '{m.Groups[1].Value}' 可空但没有默认值" +
                                "（会被 MEAI 当成必填，模型少传一个参数就抛 ArgumentException）");
                        }

                        break;
                    }
                }
            }
        }

        Assert.True(
            violations.Count == 0,
            "工具 lambda 的可空参数必须带默认值（如 `string? from = null`、`int? limit = null`）：\n"
            + string.Join("\n", violations));
    }
}
