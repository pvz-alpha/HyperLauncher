using System.Globalization;
using System.Text;
using System.Text.Json;
using HyperSDK.Abstractions;
using HyperSDK.Content;

namespace HyperSDK.Platform;

/// <summary>
/// 动态壁纸低性能自动降级判定引擎。
/// 完整对照官方 1.7.3.1704 Games.exe PerfDegradationJudge.cpp
/// (0x140418470 / 0x140419B70 / 0x14041A880 / 0x14041B170 / 0x14041C420 / 0x14041C9B0 / 0x140419230 / 0x14041CF20)。
/// </summary>
public static class VideoDegradationJudge
{
    // 对应 0x140419450 的 10 个噪声词
    private static readonly HashSet<string> NoiseTokens = new(StringComparer.Ordinal)
    {
        "NVIDIA",
        "GEFORCE",
        "AMD",
        "RADEON",
        "INTEL",
        "QUALCOMM",
        "CORPORATION",
        "GPU",
        "GRAPHICS",
        "ADAPTER",
    };

    // 对应 0x140419750 的 5 个变体尾缀（命中后紧跟这些词时视为不同型号，不触发降级）
    private static readonly HashSet<string> VariantSuffixTokens = new(StringComparer.Ordinal)
    {
        "TI",
        "SUPER",
        "XT",
        "XTX",
        "REFRESH",
    };

    private static readonly string[] IntelCorePrefixes = ["I9", "I7", "I5", "I3"];

    public static VideoDegradationResult Evaluate(
        VideoDegradationPolicyDto policy,
        PerfHardwareProfile hardware)
    {
        ArgumentNullException.ThrowIfNull(policy);
        ArgumentNullException.ThrowIfNull(hardware);

        var cpuName = hardware.CpuName ?? "";
        var gpuName = PerfHardwareCollector.SelectTargetGpuName(hardware.Gpus);
        return Evaluate(policy, cpuName, gpuName);
    }

    public static VideoDegradationResult Evaluate(
        VideoDegradationPolicyDto policy,
        string cpuName,
        string gpuName)
    {
        ArgumentNullException.ThrowIfNull(policy);

        cpuName ??= "";
        gpuName ??= "";

        if (!policy.OpenAuto)
        {
            return new VideoDegradationResult
            {
                Ready = true,
                ShouldDegrade = false,
                State = "skipped",
                Trigger = "",
                CpuName = cpuName,
                GpuName = gpuName,
            };
        }

        if (MatchConfigRules(policy.CpuConfig, cpuName, isCpu: true, out var trigger) ||
            MatchConfigRules(policy.GpuConfig, gpuName, isCpu: false, out trigger))
        {
            return new VideoDegradationResult
            {
                Ready = true,
                ShouldDegrade = true,
                State = "triggered",
                Trigger = trigger,
                CpuName = cpuName,
                GpuName = gpuName,
            };
        }

        return new VideoDegradationResult
        {
            Ready = true,
            ShouldDegrade = false,
            State = "passed",
            Trigger = "",
            CpuName = cpuName,
            GpuName = gpuName,
        };
    }

    internal static bool MatchConfigRules(string? configJson, string modelName, bool isCpu, out string trigger)
    {
        trigger = "";
        if (string.IsNullOrEmpty(configJson) || string.IsNullOrEmpty(modelName)) return false;

        VideoDegradationRuleConfig? config;
        try
        {
            config = JsonSerializer.Deserialize(configJson, GameContentJsonContext.Default.VideoDegradationRuleConfig);
        }
        catch (JsonException)
        {
            return false;
        }

        if (config is null) return false;

        // 1. 先检查 blacklistModels (0x140419B70 -> 0x1404199B0)
        if (config.BlacklistModels is { Count: > 0 } blacklist)
        {
            foreach (var item in blacklist)
            {
                if (string.IsNullOrEmpty(item)) continue;
                if (MatchesBlacklistItem(modelName, item))
                {
                    trigger = isCpu ? "cpu_blacklist" : "gpu_blacklist";
                    return true;
                }
            }
        }

        // 2. 再检查 rules (0x140419B70 -> MatchCpuSeriesRule / MatchGpuSeriesRule)
        if (config.Rules is { Count: > 0 } rules)
        {
            foreach (var rule in rules)
            {
                if (rule is null || string.IsNullOrEmpty(rule.Series)) continue;

                var vendor = rule.Vendor ?? "";
                if (isCpu)
                {
                    if (MatchCpuSeriesRule(modelName, vendor, rule.Series, rule.MaxGeneration))
                    {
                        trigger = "cpu_rule";
                        return true;
                    }
                }
                else
                {
                    if (MatchGpuSeriesRule(modelName, vendor, rule.Series))
                    {
                        trigger = "gpu_rule";
                        return true;
                    }
                }
            }
        }

        return false;
    }

    internal static bool MatchesBlacklistItem(string modelName, string blacklistItem)
    {
        var modelTokens = TokenizeForMatch(modelName);
        var itemTokens = TokenizeForMatch(blacklistItem);
        return ContainsTokenSequenceWithVariantGuard(modelTokens, itemTokens);
    }

    internal static bool MatchCpuSeriesRule(string cpuName, string vendor, string series, int? maxGeneration)
    {
        var cpuUpper = ToAsciiUpper(cpuName);
        if (!MatchesVendorDirect(cpuUpper, vendor)) return false;

        var seriesUpper = ToAsciiUpper(series);
        if (seriesUpper is "PENTIUM" or "CELERON" or "ATHLON" or "FX")
            return cpuUpper.Contains(seriesUpper, StringComparison.Ordinal);

        if (seriesUpper is "I3" or "I5" or "I7" or "I9")
        {
            if (!TryParseIntelCore(cpuUpper, out var parsedSeries, out var generation)) return false;
            if (!string.Equals(ToAsciiUpper(parsedSeries), seriesUpper, StringComparison.Ordinal)) return false;
            return !maxGeneration.HasValue || generation <= maxGeneration.Value;
        }

        if (seriesUpper.Contains("RYZEN", StringComparison.Ordinal))
        {
            if (!TryParseAmdRyzen(cpuUpper, out var parsedSeries, out var generation)) return false;
            if (!string.Equals(ToAsciiUpper(parsedSeries), seriesUpper, StringComparison.Ordinal)) return false;
            return !maxGeneration.HasValue || generation <= maxGeneration.Value;
        }

        var cpuTokens = SplitBasicTokens(cpuName);
        var seriesTokens = SplitBasicTokens(series);
        return ContainsTokenSequenceWithVariantGuard(cpuTokens, seriesTokens);
    }

    internal static bool MatchGpuSeriesRule(string gpuName, string vendor, string series)
    {
        var gpuUpper = ToAsciiUpper(gpuName);
        if (!MatchesGpuVendor(gpuUpper, vendor)) return false;

        var seriesUpper = ToAsciiUpper(series);
        if (seriesUpper == "MX")
        {
            var tokens = SplitAlphaNumericTokens(SplitBasicTokens(gpuName));
            foreach (var token in tokens)
            {
                if (token == "MX") return true;
                if (token.Length > 2 && token.StartsWith("MX", StringComparison.Ordinal))
                {
                    var allDigits = true;
                    for (var i = 2; i < token.Length; i++)
                    {
                        if (!IsAsciiDigit(token[i]))
                        {
                            allDigits = false;
                            break;
                        }
                    }

                    if (allDigits) return true;
                }
            }

            return false;
        }

        var gpuTokens = TokenizeForMatch(gpuName);
        var seriesTokens = TokenizeForMatch(series);
        return ContainsTokenSequenceWithVariantGuard(gpuTokens, seriesTokens);
    }

    private static bool MatchesVendorDirect(string modelUpper, string vendor)
    {
        var vendorUpper = ToAsciiUpper(vendor);
        return vendorUpper.Length == 0 || modelUpper.Contains(vendorUpper, StringComparison.Ordinal);
    }

    private static bool MatchesGpuVendor(string gpuUpper, string vendor)
    {
        if (MatchesVendorDirect(gpuUpper, vendor)) return true;

        var vendorUpper = ToAsciiUpper(vendor);
        if (vendorUpper == "NVIDIA")
        {
            return gpuUpper.Contains("GEFORCE", StringComparison.Ordinal) ||
                   gpuUpper.Contains("QUADRO", StringComparison.Ordinal) ||
                   gpuUpper.Contains("TESLA", StringComparison.Ordinal) ||
                   gpuUpper.Contains("RTX", StringComparison.Ordinal) ||
                   gpuUpper.Contains("GTX", StringComparison.Ordinal) ||
                   gpuUpper.Contains("GT", StringComparison.Ordinal);
        }

        if (vendorUpper == "AMD")
        {
            return gpuUpper.Contains("RADEON", StringComparison.Ordinal) ||
                   gpuUpper.Contains("AMD", StringComparison.Ordinal);
        }

        return false;
    }

    /// <summary>对照 0x14041C420 解析 Intel Core i3/i5/i7/i9 系列与代际。</summary>
    internal static bool TryParseIntelCore(string cpuUpper, out string series, out int generation)
    {
        series = "";
        generation = 0;

        foreach (var prefix in IntelCorePrefixes)
        {
            var index = cpuUpper.IndexOf(prefix, StringComparison.Ordinal);
            while (index >= 0)
            {
                var pos = index + prefix.Length;
                while (pos < cpuUpper.Length && cpuUpper[pos] is ' ' or '-' or '_') pos++;

                if (pos < cpuUpper.Length && IsAsciiDigit(cpuUpper[pos]))
                {
                    var start = pos;
                    while (pos < cpuUpper.Length && IsAsciiDigit(cpuUpper[pos])) pos++;
                    var digits = cpuUpper[start..pos];

                    if (TryParseIntelGenPrefix(cpuUpper, out var prefixGen))
                    {
                        generation = prefixGen;
                        series = "i" + prefix[1..];
                        return true;
                    }

                    if (TryParseIntelGenFromModelDigits(digits, out var modelGen))
                    {
                        generation = modelGen;
                        series = "i" + prefix[1..];
                        return true;
                    }
                }

                index = cpuUpper.IndexOf(prefix, index + 1, StringComparison.Ordinal);
            }
        }

        return false;
    }

    /// <summary>对照 0x14041C9B0 解析开头的 "12th Gen" / "13th Gen" 等前缀。</summary>
    private static bool TryParseIntelGenPrefix(string cpuUpper, out int generation)
    {
        generation = 0;
        var pos = 0;
        while (pos < cpuUpper.Length && IsAsciiSpace(cpuUpper[pos])) pos++;
        if (pos >= cpuUpper.Length || !IsAsciiDigit(cpuUpper[pos])) return false;

        var start = pos;
        while (pos < cpuUpper.Length && IsAsciiDigit(cpuUpper[pos])) pos++;
        if (pos == start || pos + 2 > cpuUpper.Length) return false;

        var ordinal = cpuUpper.AsSpan(pos, 2);
        if (!ordinal.Equals("ST", StringComparison.Ordinal) &&
            !ordinal.Equals("ND", StringComparison.Ordinal) &&
            !ordinal.Equals("RD", StringComparison.Ordinal) &&
            !ordinal.Equals("TH", StringComparison.Ordinal))
        {
            return false;
        }

        pos += 2;
        if (pos >= cpuUpper.Length || !IsAsciiSpace(cpuUpper[pos])) return false;
        while (pos < cpuUpper.Length && IsAsciiSpace(cpuUpper[pos])) pos++;

        if (pos + 3 > cpuUpper.Length || !cpuUpper.AsSpan(pos, 3).Equals("GEN", StringComparison.Ordinal))
            return false;

        var afterGen = pos + 3;
        if (afterGen < cpuUpper.Length && IsAsciiLetter(cpuUpper[afterGen])) return false;

        var digitEnd = start;
        while (digitEnd < cpuUpper.Length && IsAsciiDigit(cpuUpper[digitEnd])) digitEnd++;
        return int.TryParse(cpuUpper.AsSpan(start, digitEnd - start), NumberStyles.Integer, CultureInfo.InvariantCulture, out generation) &&
               generation > 0;
    }

    /// <summary>对照 0x140419230 从型号数字串解析 Intel 代际。</summary>
    private static bool TryParseIntelGenFromModelDigits(string digits, out int generation)
    {
        generation = 0;
        if (digits.Length >= 5)
        {
            // 对应 0x140419260: lea r8, [rax-3] -> 取前 (len - 3) 位
            var prefix = digits.AsSpan(0, digits.Length - 3);
            return int.TryParse(prefix, NumberStyles.Integer, CultureInfo.InvariantCulture, out generation) && generation > 0;
        }

        if (digits.Length == 4)
        {
            if (digits[0] == '1')
            {
                return int.TryParse(digits.AsSpan(0, 2), NumberStyles.Integer, CultureInfo.InvariantCulture, out generation) &&
                       generation >= 10;
            }

            generation = digits[0] - '0';
            return generation is >= 2 and <= 9;
        }

        return false;
    }

    /// <summary>对照 0x14041CF20 解析 AMD Ryzen 3/5/7/9 系列与代际。</summary>
    internal static bool TryParseAmdRyzen(string cpuUpper, out string series, out int generation)
    {
        series = "";
        generation = 0;

        var index = cpuUpper.IndexOf("RYZEN", StringComparison.Ordinal);
        if (index < 0) return false;

        var pos = index + 5;
        while (pos < cpuUpper.Length && IsAsciiSpace(cpuUpper[pos])) pos++;
        if (pos >= cpuUpper.Length || !IsAsciiDigit(cpuUpper[pos])) return false;

        var tier = cpuUpper[pos];
        if (tier is not ('3' or '5' or '7' or '9')) return false;

        pos++;
        while (pos < cpuUpper.Length && IsAsciiSpace(cpuUpper[pos])) pos++;
        if (pos >= cpuUpper.Length || !IsAsciiDigit(cpuUpper[pos])) return false;

        generation = cpuUpper[pos] - '0';
        series = "Ryzen " + tier;
        return true;
    }

    /// <summary>对照 0x14041BE00：基本切分 -> 字母数字拆分 -> 去除噪声词（全去空则保留未过滤结果）。</summary>
    internal static List<string> TokenizeForMatch(string text)
    {
        var split = SplitAlphaNumericTokens(SplitBasicTokens(text));
        var filtered = new List<string>(split.Count);
        foreach (var token in split)
        {
            if (!NoiseTokens.Contains(token)) filtered.Add(token);
        }

        return filtered.Count > 0 ? filtered : split;
    }

    /// <summary>对照 0x14041D320：转大写并按空白、'-'、'_' 切分。</summary>
    private static List<string> SplitBasicTokens(string text)
    {
        var upper = ToAsciiUpper(text);
        var tokens = new List<string>();
        var start = -1;

        for (var i = 0; i < upper.Length; i++)
        {
            var c = upper[i];
            if (IsAsciiSpace(c) || c is '-' or '_')
            {
                if (start >= 0)
                {
                    tokens.Add(upper[start..i]);
                    start = -1;
                }
            }
            else if (start < 0)
            {
                start = i;
            }
        }

        if (start >= 0) tokens.Add(upper[start..]);
        return tokens;
    }

    /// <summary>对照 0x140418FD0：按数字/非数字边界继续拆分 token。</summary>
    private static List<string> SplitAlphaNumericTokens(List<string> basicTokens)
    {
        var result = new List<string>(basicTokens.Count * 2);
        var current = new StringBuilder();

        foreach (var token in basicTokens)
        {
            current.Clear();
            foreach (var c in token)
            {
                if (current.Length > 0 && IsAsciiDigit(current[^1]) != IsAsciiDigit(c))
                {
                    result.Add(current.ToString());
                    current.Clear();
                }

                current.Append(c);
            }

            if (current.Length > 0) result.Add(current.ToString());
        }

        return result;
    }

    /// <summary>对照 0x14041BC80：连续子序列匹配，且匹配尾随 token 不能是 TI/SUPER/XT/XTX/REFRESH。</summary>
    private static bool ContainsTokenSequenceWithVariantGuard(List<string> modelTokens, List<string> patternTokens)
    {
        if (patternTokens.Count == 0 || patternTokens.Count > modelTokens.Count) return false;

        var limit = modelTokens.Count - patternTokens.Count;
        for (var start = 0; start <= limit; start++)
        {
            var matched = true;
            for (var i = 0; i < patternTokens.Count; i++)
            {
                if (!string.Equals(modelTokens[start + i], patternTokens[i], StringComparison.Ordinal))
                {
                    matched = false;
                    break;
                }
            }

            if (!matched) continue;

            var nextIndex = start + patternTokens.Count;
            if (nextIndex >= modelTokens.Count || !VariantSuffixTokens.Contains(modelTokens[nextIndex]))
                return true;
        }

        return false;
    }

    private static string ToAsciiUpper(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return string.Create(text.Length, text, static (span, source) =>
        {
            for (var i = 0; i < source.Length; i++)
            {
                var c = source[i];
                span[i] = c is >= 'a' and <= 'z' ? (char)(c - ('a' - 'A')) : c;
            }
        });
    }

    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';
    private static bool IsAsciiLetter(char c) => c is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z');
    private static bool IsAsciiSpace(char c) => c is ' ' or '\t' or '\r' or '\n' or '\v' or '\f';
}
