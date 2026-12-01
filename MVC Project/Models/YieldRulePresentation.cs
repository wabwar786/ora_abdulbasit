using System.Globalization;
using System.Text.RegularExpressions;

namespace Orapmshms.Models;

// Display only: never used by the yield pricing engine.
public static class YieldRulePresentation
{
    public const string DefaultColour = "#D28B24";
    public static bool IsValid(string? value) => value != null && Regex.IsMatch(value, @"\A#[0-9a-fA-F]{6}\z");
    public static string Normalize(string? value) => IsValid(value) ? value!.ToUpperInvariant() : DefaultColour;
    public static string Tint(string? value)
    {
        var hex = Normalize(value);
        int Mix(int i) => (int)Math.Round(255 * 0.78 + int.Parse(hex.Substring(i, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture) * 0.22);
        return $"#{Mix(1):X2}{Mix(3):X2}{Mix(5):X2}";
    }
    public static string Trigger(YieldRuleListItem rule)
    {
        string Number(decimal? v) => v?.ToString("0.##", CultureInfo.InvariantCulture) ?? "—";
        string Range() => $"{Number(rule.OccupancyMin)}–{Number(rule.OccupancyMax)}%";
        string Time(TimeSpan? v) => v?.ToString(@"hh\:mm", CultureInfo.InvariantCulture) ?? "—";
        return rule.RuleType.ToUpperInvariant() switch
        {
            "OCC_PCT_PROPERTY" => $"Property occupancy {Range()}",
            "OCC_PCT_ROOMTYPE" => $"Room-type occupancy {Range()}",
            "CLOSE_AT_OCCUPANCY" => $"Close at room-type occupancy {Range()}",
            "ADVANCE_BOOKING" => $"Advance booking {rule.ThresholdMin}–{rule.ThresholdMax} days",
            "TIMED_DISCOUNT" => $"Hotel time {Time(rule.TimeFrom)}–{Time(rule.TimeTo)}",
            _ => string.IsNullOrWhiteSpace(rule.RuleType) ? "Trigger unavailable" : rule.RuleType
        };
    }
    public static string Adjustment(YieldRuleListItem rule, string? currency = null)
    {
        if (!rule.ChangeValue.HasValue) return "—";
        var percent = string.Equals(rule.ChangeUnit, "PERCENT", StringComparison.OrdinalIgnoreCase);
        var number = rule.ChangeValue.Value.ToString("0.##", CultureInfo.InvariantCulture);
        var amount = percent ? number + "%" : string.IsNullOrWhiteSpace(currency) ? number + " (amount)" : currency + " " + number;
        return rule.ChangeType.ToUpperInvariant() switch
        {
            "INCREASE" => "+" + amount,
            "DECREASE" => "−" + amount,
            "SET" => "Set to " + amount + (percent ? " of base" : ""),
            _ => amount
        };
    }
}
