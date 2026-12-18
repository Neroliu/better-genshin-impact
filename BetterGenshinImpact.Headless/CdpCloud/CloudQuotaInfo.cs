using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace BetterGenshinImpact.Headless.CdpCloud;

/// <summary>
/// 统一云游戏时长与畅玩卡配额结构（跨 5 款游戏保持一致的 snake_case JSON 契约）。
/// 严格遵循零误报原则：仅在明确确认（checked==true 且 has_pass==false 且 remaining_minutes==0，
/// 或出现明确时长不足/剩余时长为 0 提示且未持有畅玩卡）时才将 Exhausted 置为 true。
/// </summary>
public sealed class CloudQuotaInfo
{
    public const string NoPlaytimeErrorMessage = "云游戏无畅玩卡且可用游戏时长为 0，已自动停止任务";
    public const string NoPlaytimeErrorCode = "NO_PLAYTIME";
    public const int NoPlaytimeExitCode = 22;

    [JsonPropertyName("supported")]
    public bool Supported { get; init; } = true;

    [JsonPropertyName("checked")]
    public bool Checked { get; init; }

    [JsonPropertyName("has_pass")]
    public bool? HasPass { get; init; }

    [JsonPropertyName("pass_name")]
    public string PassName { get; init; } = string.Empty;

    [JsonPropertyName("pass_days_left")]
    public int? PassDaysLeft { get; init; }

    [JsonPropertyName("pass_expire_text")]
    public string PassExpireText { get; init; } = string.Empty;

    [JsonPropertyName("remaining_minutes")]
    public int? RemainingMinutes { get; init; }

    [JsonPropertyName("free_minutes")]
    public int? FreeMinutes { get; init; }

    [JsonPropertyName("paid_minutes")]
    public int? PaidMinutes { get; init; }

    [JsonPropertyName("remaining_text")]
    public string RemainingText { get; init; } = string.Empty;

    [JsonPropertyName("can_play")]
    public bool? CanPlay { get; init; }

    [JsonPropertyName("exhausted")]
    public bool Exhausted { get; init; }

    [JsonPropertyName("raw_summary")]
    public string RawSummary { get; init; } = string.Empty;

    public static CloudQuotaInfo Empty(bool supported = true) => new()
    {
        Supported = supported,
        Checked = false,
        HasPass = null,
        PassName = string.Empty,
        PassDaysLeft = null,
        PassExpireText = string.Empty,
        RemainingMinutes = null,
        FreeMinutes = null,
        PaidMinutes = null,
        RemainingText = string.Empty,
        CanPlay = null,
        Exhausted = false,
        RawSummary = string.Empty
    };

    public static CloudQuotaInfo CreateExhausted(string? rawSummary = null) => new()
    {
        Supported = true,
        Checked = true,
        HasPass = false,
        PassName = "畅玩卡",
        PassDaysLeft = null,
        PassExpireText = string.Empty,
        RemainingMinutes = 0,
        FreeMinutes = null,
        PaidMinutes = null,
        RemainingText = "0分钟",
        CanPlay = false,
        Exhausted = true,
        RawSummary = string.IsNullOrWhiteSpace(rawSummary) ? NoPlaytimeErrorMessage : rawSummary.Trim()
    };

    public static string FormatRemainingMinutes(int? minutes)
    {
        if (minutes is null) return string.Empty;
        var total = Math.Max(0, minutes.Value);
        if (total == 0) return "0分钟";
        var hours = total / 60;
        var mins = total % 60;
        if (hours > 0 && mins > 0) return $"{hours}小时{mins}分钟";
        if (hours > 0) return $"{hours}小时";
        return $"{mins}分钟";
    }

    private static readonly Regex PassActiveDaysRegex = new(
        @"(?<name>尊享畅玩卡|畅玩卡|无限畅玩|畅玩会员|月卡)\s*[:：]?\s*(?:有效期内|生效中|已开通)?\s*剩余\s*(?<days>\d+)\s*天",
        RegexOptions.Compiled);

    private static readonly Regex PassActiveDaysRevRegex = new(
        @"剩余\s*(?<days>\d+)\s*天[^\n]{0,12}(?<name>尊享畅玩卡|畅玩卡|畅玩会员)",
        RegexOptions.Compiled);

    private static readonly Regex PassActiveHoursRegex = new(
        @"(?<name>尊享畅玩卡|畅玩卡|无限畅玩|畅玩会员|月卡)\s*[:：]?\s*剩余\s*(?<hours>\d+)\s*小时",
        RegexOptions.Compiled);

    private static readonly Regex PassActiveExpireRegex = new(
        @"(?<name>尊享畅玩卡|畅玩卡|无限畅玩|畅玩会员|月卡)[^\n]{0,16}(?:有效期(?:至|到)\s*(?<dt1>\d{4}[-/.年]\d{1,2}[-/.月]\d{1,2}日?)|(?<dt2>\d{4}[-/.]\d{1,2}[-/.]\d{1,2})\s*到期)",
        RegexOptions.Compiled);

    private static readonly Regex PassActiveStatusRegex = new(
        @"(?<name>尊享畅玩卡|畅玩卡|无限畅玩|畅玩会员)\s*[:：]?\s*(?<status>已开通|生效中|无限畅玩中|畅玩中|有效期内)",
        RegexOptions.Compiled);

    private static readonly Regex PassInactiveAfterRegex = new(
        @"(?<name>尊享畅玩卡|畅玩卡|畅玩会员)[^\n]{0,16}(?:未开通|未生效|已过期|已到期|已失效|立即开通|去开通|立即购买|去购买)",
        RegexOptions.Compiled);

    private static readonly Regex PassInactiveBeforeRegex = new(
        @"(?:未开通|无|立即开通|去开通|开通|购买)\s*(?<name>尊享畅玩卡|畅玩卡|畅玩会员)",
        RegexOptions.Compiled);

    private static readonly Regex FreeDurationRegex = BuildLabeledDurationRegex(@"剩余免费时长|今日免费时长|免费时长");
    private static readonly Regex PaidDurationRegex = BuildLabeledDurationRegex(@"米云币时长|星云币时长|付费时长|云币时长|米云币|星云币");
    private static readonly Regex GenericTotalDurationRegex = BuildLabeledDurationRegex(@"剩余可用时长|可用游戏时长|可用时长|剩余游戏时长|剩余时长|游戏时长");

    private static readonly Regex CoinRawRegex = new(
        @"(?:米云币|星云币)\s*[:：]?\s*(\d[\d,]*)(?:\s*(?:币|个))?(?!\s*(?:小时|分|天|元|¥))",
        RegexOptions.Compiled);

    private static readonly Regex HardZeroDurationRegex = new(
        @"米云币时长不足|星云币时长不足|无法消耗免费时长|免费时长已用完且无付费时长|付费时长已耗尽|剩余时长为\s*0|可用(?:游戏)?时长为\s*0|暂无可用时长|时长已用尽|时长已耗尽|游戏时间已耗尽|(?:云游戏|游戏|可用|剩余)?时长不足|请购买时长",
        RegexOptions.Compiled);

    private static readonly Regex HmRegex = new(@"(\d+)\s*(?:小时|时)\s*(\d+)\s*分(?:钟)?", RegexOptions.Compiled);
    private static readonly Regex HmsRegex = new(@"\b(\d{1,3}):(\d{2}):(\d{2})\b", RegexOptions.Compiled);
    private static readonly Regex HRegex = new(@"(\d+)\s*小时", RegexOptions.Compiled);
    private static readonly Regex MRegex = new(@"(\d+)\s*分(?:钟)?", RegexOptions.Compiled);
    private static readonly Regex BareNumRegex = new(@"^\s*(\d+)\s*$", RegexOptions.Compiled);
    private static readonly Regex DatePartsRegex = new(@"(\d{4})[-/.年](\d{1,2})[-/.月](\d{1,2})", RegexOptions.Compiled);

    private static Regex BuildLabeledDurationRegex(string labelPattern) => new(
        $@"(?:{labelPattern})[^\n\d]{{0,16}}(?:(?:可兑换|约|为)\s*)?(?:(?<hm_h>\d+)\s*(?:小时|时)\s*(?<hm_m>\d+)\s*分(?:钟)?|(?<hms_h>\d{{1,3}}):(?<hms_m>\d{{2}}):(?<hms_s>\d{{2}})|(?<h>\d+)\s*小时|(?<m>\d[\d,]*)\s*分(?:钟)?)",
        RegexOptions.Compiled);

    private static int? ParseDurationExpr(string? raw, bool allowBareNumber = false)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var s = raw.Replace(",", "").Trim();
        if (string.IsNullOrEmpty(s)) return null;

        var mHm = HmRegex.Match(s);
        if (mHm.Success && int.TryParse(mHm.Groups[1].Value, out var h1) && int.TryParse(mHm.Groups[2].Value, out var m1))
            return h1 * 60 + m1;

        var mHms = HmsRegex.Match(s);
        if (mHms.Success
            && int.TryParse(mHms.Groups[1].Value, out var hh)
            && int.TryParse(mHms.Groups[2].Value, out var mm)
            && int.TryParse(mHms.Groups[3].Value, out var ss))
        {
            var total = hh * 60 + mm;
            return total == 0 && ss > 0 ? 1 : total;
        }

        var mH = HRegex.Match(s);
        if (mH.Success && int.TryParse(mH.Groups[1].Value, out var hOnly))
            return hOnly * 60;

        var mM = MRegex.Match(s);
        if (mM.Success && int.TryParse(mM.Groups[1].Value, out var mOnly))
            return mOnly;

        if (allowBareNumber)
        {
            var mNum = BareNumRegex.Match(s);
            if (mNum.Success && int.TryParse(mNum.Groups[1].Value, out var bare))
                return bare;
        }
        return null;
    }

    private static int? MatchLabeledMinutes(string text, Regex regex)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var m = regex.Match(text);
        if (!m.Success) return null;

        if (m.Groups["hm_h"].Success
            && int.TryParse(m.Groups["hm_h"].Value, out var h1)
            && int.TryParse(m.Groups["hm_m"].Value, out var m1))
            return h1 * 60 + m1;

        if (m.Groups["hms_h"].Success
            && int.TryParse(m.Groups["hms_h"].Value, out var hh)
            && int.TryParse(m.Groups["hms_m"].Value, out var mm)
            && int.TryParse(m.Groups["hms_s"].Value, out var ss))
        {
            var total = hh * 60 + mm;
            return total == 0 && ss > 0 ? 1 : total;
        }

        if (m.Groups["h"].Success && int.TryParse(m.Groups["h"].Value, out var hOnly))
            return hOnly * 60;

        if (m.Groups["m"].Success && int.TryParse(m.Groups["m"].Value.Replace(",", ""), out var mOnly))
            return mOnly;

        return null;
    }

    private static int? ParseExpireDaysLeft(string? dateStr)
    {
        if (string.IsNullOrWhiteSpace(dateStr)) return null;
        var m = DatePartsRegex.Match(dateStr);
        if (!m.Success) return null;
        if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var y)
            && int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var mo)
            && int.TryParse(m.Groups[3].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var d))
        {
            try
            {
                var exp = new DateTime(y, mo, d);
                return Math.Max(0, (exp.Date - DateTime.Now.Date).Days);
            }
            catch
            {
                return null;
            }
        }
        return null;
    }

    private static string JoinNonEmpty(params string?[] parts)
    {
        var list = new List<string>(parts.Length);
        foreach (var p in parts)
        {
            var trimmed = (p ?? string.Empty).Trim();
            if (!string.IsNullOrEmpty(trimmed)) list.Add(trimmed);
        }
        return string.Join('\n', list);
    }

    public static CloudQuotaInfo ParseFromText(
        string? text,
        string? freeRaw = null,
        string? paidRaw = null,
        string? passRaw = null,
        string? walletText = null,
        string? dialogText = null,
        bool walletRendered = false,
        bool explicitZeroError = false)
    {
        var passPool = JoinNonEmpty(passRaw, walletText, text);
        var durationPool = JoinNonEmpty(walletText, text);
        var promptPool = JoinNonEmpty(dialogText, text);

        bool? hasPass = null;
        var passName = string.Empty;
        int? passDaysLeft = null;
        var passExpireText = string.Empty;

        // 1. 优先识别有效畅玩卡（避免误匹配“开通畅玩卡”等推广文案）
        if (!string.IsNullOrEmpty(passPool))
        {
            var mDays = PassActiveDaysRegex.Match(passPool);
            if (!mDays.Success) mDays = PassActiveDaysRevRegex.Match(passPool);

            if (mDays.Success && int.TryParse(mDays.Groups["days"].Value, out var days))
            {
                hasPass = true;
                passName = mDays.Groups["name"].Value;
                passDaysLeft = days;
                passExpireText = $"剩余{days}天";
            }
            else if (PassActiveHoursRegex.Match(passPool) is { Success: true } mHours
                     && int.TryParse(mHours.Groups["hours"].Value, out var hours))
            {
                hasPass = true;
                passName = mHours.Groups["name"].Value;
                passDaysLeft = 0;
                passExpireText = $"剩余{hours}小时";
            }
            else if (PassActiveExpireRegex.Match(passPool) is { Success: true } mExp)
            {
                hasPass = true;
                passName = mExp.Groups["name"].Value;
                var dtStr = mExp.Groups["dt1"].Success ? mExp.Groups["dt1"].Value : mExp.Groups["dt2"].Value;
                passExpireText = string.IsNullOrEmpty(dtStr) ? "生效中" : $"有效期至{dtStr}";
                passDaysLeft = ParseExpireDaysLeft(dtStr);
            }
            else if (PassActiveStatusRegex.Match(passPool) is { Success: true } mStatus)
            {
                hasPass = true;
                passName = mStatus.Groups["name"].Value;
                passExpireText = mStatus.Groups["status"].Value;
            }
            else if (passPool.Contains("本次游戏将使用畅玩卡无限畅玩", StringComparison.Ordinal))
            {
                hasPass = true;
                passName = "畅玩卡";
                passExpireText = "生效中";
            }
            else
            {
                var mInactive = PassInactiveAfterRegex.Match(passPool);
                if (!mInactive.Success) mInactive = PassInactiveBeforeRegex.Match(passPool);
                if (mInactive.Success)
                {
                    hasPass = false;
                    passName = mInactive.Groups["name"].Value;
                }
                else if (passPool.Contains("无畅玩卡", StringComparison.Ordinal))
                {
                    hasPass = false;
                    passName = "畅玩卡";
                }
            }
        }

        // 2. 解析免费时长与米云币/付费时长
        var freeMinutes = ParseDurationExpr(freeRaw, allowBareNumber: true);
        var paidMinutes = ParseDurationExpr(paidRaw, allowBareNumber: true);

        if (freeMinutes is null && !string.IsNullOrEmpty(durationPool))
            freeMinutes = MatchLabeledMinutes(durationPool, FreeDurationRegex);
        if (paidMinutes is null && !string.IsNullOrEmpty(durationPool))
            paidMinutes = MatchLabeledMinutes(durationPool, PaidDurationRegex);
        if (paidMinutes is null && !string.IsNullOrEmpty(durationPool))
        {
            var mCoin = CoinRawRegex.Match(durationPool);
            if (mCoin.Success && int.TryParse(mCoin.Groups[1].Value.Replace(",", ""), out var coins))
            {
                paidMinutes = coins == 0 ? 0 : Math.Max(1, coins / 10);
            }
        }

        var genericTotal = !string.IsNullOrEmpty(durationPool)
            ? MatchLabeledMinutes(durationPool, GenericTotalDurationRegex)
            : null;

        // 钱包容器已完整渲染且免费与付费时长均已解析，但未出现任何有效畅玩卡状态时，可确认无畅玩卡
        if (hasPass is null && walletRendered && freeMinutes is not null && paidMinutes is not null)
        {
            hasPass = false;
            if (string.IsNullOrEmpty(passName)) passName = "畅玩卡";
        }

        // 3. 检测明确的时长不足/剩余时长为 0 弹窗或提示
        var explicitZeroMatch = !string.IsNullOrEmpty(promptPool)
            ? HardZeroDurationRegex.Match(promptPool)
            : Match.Empty;
        var explicitZero = explicitZeroError || explicitZeroMatch.Success;
        if (!explicitZero
            && !string.IsNullOrEmpty(promptPool)
            && promptPool.Contains("免费时长已用完", StringComparison.Ordinal)
            && hasPass != true
            && (paidMinutes == 0 || (paidMinutes is null && !string.IsNullOrWhiteSpace(dialogText))))
        {
            explicitZero = true;
        }

        // 4. 安全汇总总可用时长（免费为 0 但付费未知时不误判总时长为 0）
        int? remainingMinutes;
        if (freeMinutes is not null && paidMinutes is not null)
            remainingMinutes = freeMinutes.Value + paidMinutes.Value;
        else if (freeMinutes is > 0)
            remainingMinutes = freeMinutes;
        else if (paidMinutes is > 0)
            remainingMinutes = paidMinutes;
        else if (genericTotal is not null)
            remainingMinutes = genericTotal;
        else if (explicitZero && hasPass != true)
            remainingMinutes = 0;
        else
            remainingMinutes = null;

        var isChecked = hasPass is not null
                        || freeMinutes is not null
                        || paidMinutes is not null
                        || remainingMinutes is not null
                        || explicitZero;

        var exhausted = false;
        if (explicitZero && hasPass != true)
        {
            exhausted = true;
            if (hasPass is null)
            {
                hasPass = false;
                if (string.IsNullOrEmpty(passName)) passName = "畅玩卡";
            }
            remainingMinutes ??= 0;
        }
        else if (isChecked && hasPass == false && remainingMinutes == 0)
        {
            exhausted = true;
        }

        bool? canPlay = exhausted
            ? false
            : (hasPass == true || remainingMinutes is > 0 ? true : null);

        var remainingText = FormatRemainingMinutes(remainingMinutes);

        var summaryParts = new List<string>();
        if (hasPass == true)
        {
            var label = string.IsNullOrEmpty(passName) ? "畅玩卡" : passName;
            summaryParts.Add(string.IsNullOrEmpty(passExpireText) ? label : $"{label} {passExpireText}");
        }
        else if (hasPass == false)
        {
            summaryParts.Add($"未开通{(string.IsNullOrEmpty(passName) ? "畅玩卡" : passName)}");
        }

        if (remainingMinutes is not null)
        {
            var detailBits = new List<string>();
            if (freeMinutes is not null) detailBits.Add($"免费 {freeMinutes.Value}分钟");
            if (paidMinutes is not null) detailBits.Add($"付费 {paidMinutes.Value}分钟");
            var detail = detailBits.Count > 0 ? $"（{string.Join(" / ", detailBits)}）" : string.Empty;
            summaryParts.Add($"剩余时长 {remainingText}{detail}");
        }
        else if (freeMinutes is not null)
        {
            summaryParts.Add($"免费时长 {freeMinutes.Value}分钟");
        }
        else if (paidMinutes is not null)
        {
            summaryParts.Add($"付费时长 {paidMinutes.Value}分钟");
        }

        if (explicitZeroMatch.Success)
        {
            summaryParts.Add(explicitZeroMatch.Value);
        }

        return new CloudQuotaInfo
        {
            Supported = true,
            Checked = isChecked,
            HasPass = hasPass,
            PassName = hasPass is not null ? passName : string.Empty,
            PassDaysLeft = passDaysLeft,
            PassExpireText = passExpireText,
            RemainingMinutes = remainingMinutes,
            FreeMinutes = freeMinutes,
            PaidMinutes = paidMinutes,
            RemainingText = remainingText,
            CanPlay = canPlay,
            Exhausted = exhausted,
            RawSummary = string.Join(" | ", summaryParts)
        };
    }
}
