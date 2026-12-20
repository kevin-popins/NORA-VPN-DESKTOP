using System.Text;
using System.Text.RegularExpressions;

namespace Nvp;

// Presentation metadata only: never use this value to identify or route a profile.
internal static class NoraDisplayRegion
{
    internal const string AntarcticaCode = "AQ";
    internal const string AntarcticaCountry = "Antarctica";
    internal const string AntarcticaLabel = "Антарктида";
    internal const string BermudaCode = "BM";
    internal const string BermudaLabel = "Бермуды";
    internal const string VaticanCode = "VA";
    internal const string VaticanLabel = "Ватикан";
    internal const string JapanCode = "JP";
    internal const string JapanLabel = "Japan";
    internal const string RomaniaCode = "RO";
    internal const string RomaniaLabel = "Romania";
    internal const string SouthKoreaCode = "KR";
    internal const string SouthKoreaLabel = "South Korea";

    internal static bool HasAntarcticaName(string? name)
        => Regex.IsMatch((name ?? "").Normalize(NormalizationForm.FormC),
            @"(?<![\p{L}\p{N}])(?:Антарктида|Antarctica)(?!\p{L})",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static bool IsAntarcticaCountry(string? country)
        => new[] { AntarcticaCode, AntarcticaCountry, AntarcticaLabel }
            .Contains(country?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);

    internal static bool IsAntarctica(string? name, string? country)
        => HasAntarcticaName(name) || IsAntarcticaCountry(country);

    internal static bool HasBermudaName(string? name)
        => HasName(name, @"Bermudas?|Бермуды|Бермудские\s+острова|Бермудский\s+треугольник");

    internal static bool IsBermudaCountry(string? country)
        => new[] { BermudaCode, "BMU", "Bermuda", "Bermudas", BermudaLabel, "Бермудские острова" }
            .Contains(country?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);

    internal static bool IsBermuda(string? name, string? country)
        => HasBermudaName(name) || IsBermudaCountry(country);

    internal static bool HasVaticanName(string? name)
        => HasName(name, @"Vatican(?:\s+City)?|Holy\s+See|Ватикан|Святой\s+престол");

    internal static bool IsVaticanCountry(string? country)
        => new[] { VaticanCode, "VAT", "Vatican", "Vatican City", "Holy See", VaticanLabel, "Святой престол" }
            .Contains(country?.Trim() ?? "", StringComparer.OrdinalIgnoreCase);

    internal static bool IsVatican(string? name, string? country)
        => HasVaticanName(name) || IsVaticanCountry(country);

    internal static bool HasJapanName(string? name)
        => HasName(name, @"Japan|Япония|日本|JP|JPN");

    internal static bool IsJapanCountry(string? country)
        => IsCountryAlias(country, JapanCode, "JPN", JapanLabel, "Япония", "日本");

    internal static bool IsJapan(string? name, string? country)
        => HasJapanName(name) || IsJapanCountry(country);

    internal static bool HasRomaniaName(string? name)
        => HasName(name, @"Romania|România|Румыния|RO|ROU");

    internal static bool IsRomaniaCountry(string? country)
        => IsCountryAlias(country, RomaniaCode, "ROU", RomaniaLabel, "România", "Румыния");

    internal static bool IsRomania(string? name, string? country)
        => HasRomaniaName(name) || IsRomaniaCountry(country);

    internal static bool HasSouthKoreaName(string? name)
        => !HasName(name, @"North\s*Korea|DPRK|Democratic\s+People['’]?s\s+Republic\s+of\s+Korea|Северная\s*Корея|КНДР|조선민주주의인민공화국") &&
            HasName(name, @"South\s+Korea|Republic\s+of\s+Korea|Korea,?\s+Republic\s+of|Korea\s*\(South\)|Южная\s+Корея|Республика\s+Корея|대한민국|KR|KOR");

    internal static bool IsSouthKoreaCountry(string? country)
        => IsCountryAlias(country, SouthKoreaCode, "KOR", SouthKoreaLabel, "Republic of Korea", "Korea, Republic of",
            "Korea (South)", "Korea", "Южная Корея", "Республика Корея", "Корея", "대한민국");

    internal static bool IsSouthKorea(string? name, string? country)
        => HasSouthKoreaName(name) || IsSouthKoreaCountry(country);

    private static bool IsCountryAlias(string? country, params string[] aliases)
        => aliases.Contains((country ?? "").Trim().Normalize(NormalizationForm.FormC), StringComparer.OrdinalIgnoreCase);

    private static bool HasName(string? name, string aliases)
        => Regex.IsMatch((name ?? "").Normalize(NormalizationForm.FormC),
            @"(?<![\p{L}\p{N}])(?:" + aliases + @")(?:\d+)?(?![\p{L}\p{N}])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    internal static string Country(string? name, string? country)
    {
        if (IsAntarctica(name, country)) return AntarcticaLabel;
        if (IsBermuda(name, country)) return BermudaLabel;
        if (IsVatican(name, country)) return VaticanLabel;
        if (IsJapan(name, country)) return JapanLabel;
        if (IsRomania(name, country)) return RomaniaLabel;
        if (IsSouthKorea(name, country)) return SouthKoreaLabel;
        return country ?? "";
    }

    internal static string Name(string name, string? country)
    {
        if (!IsAntarctica(name, country))
            return name;
        // This provider's compatibility flag must not leak into NORA's display.
        // The adjacent flag control renders the canonical bundled AQ image.
        return Regex.Replace(name.Replace("🇸🇴", " ", StringComparison.Ordinal), @"\s+", " ").Trim();
    }
}
