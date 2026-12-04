using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using DrillIntel.Models;

namespace DrillIntel.Services;

public enum ChannelDataType
{
    Text = 0,
    Numeric = 1,
    DateTime = 2
}

public enum NumericValidationStatus
{
    Valid = 0,
    Missing = 1,
    InvalidFormatOrNonFinite = 2,
    InvalidNegative = 3
}

public readonly record struct NumericValidationResult(NumericValidationStatus Status, double? Value, bool IsSentinel = false)
{
    public bool IsValid => Status == NumericValidationStatus.Valid;
    public bool IsMissing => Status == NumericValidationStatus.Missing;
}

public readonly record struct QcScoreSummary(double? NullableScore, double LegacyScore)
{
    public static QcScoreSummary Empty => new(null, 0.0);
}

public sealed class ColumnPlan
{
    public string SourceHeader { get; set; } = string.Empty;
    public string DbColumnName { get; set; } = string.Empty;
    public string CanonicalKey { get; set; } = string.Empty;
    public int SourceIndex { get; set; } = -1;
    public ChannelDataType DataType { get; set; } = ChannelDataType.Text;
    public bool IsMandatory { get; set; }
    public bool AllowsNegative { get; set; } = true;
    public bool AllowsNullOrSentinel { get; set; } = true;

    public bool IsNumeric => DataType == ChannelDataType.Numeric;
    public bool IsDateTimeColumn => DataType == ChannelDataType.DateTime;
    public bool IsDepthColumn => CanonicalKey.Equals("DEPTH", StringComparison.OrdinalIgnoreCase);
    public bool IsHookloadColumn => CanonicalKey.Equals("HKLD", StringComparison.OrdinalIgnoreCase);
}

public sealed class RowEvaluationResult
{
    public bool IsRowValid { get; init; }
    public bool HasValidDateTime { get; init; }
    public DateTime ParsedDateTime { get; init; }
    public string? FormattedDateTime { get; init; }
    public bool HasValidPrimaryDepth { get; init; }
    public double? PrimaryDepth { get; init; }
    public object?[] ParameterValues { get; init; } = Array.Empty<object?>();
}

/// <summary>
/// Shared validation policy for both Stage 1 (pre-import channel completeness)
/// and Stage 2 (streaming row-level quality checks).
/// Classification depends strictly on declared metadata, LAS/WITSML curve metadata,
/// and known drilling channel definitions — never on sampled row values.
/// </summary>
public static class ChannelValidationPolicy
{
    private readonly record struct ChannelRule(
        ChannelDataType DataType,
        bool AllowsNegative,
        bool AllowsNullOrSentinelInStage2);

    private static readonly Regex QcDescriptionRegex =
        new(@"QC:\s*([0-9]+(?:\.[0-9]+)?)\s*%", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly double[] BuiltInNumericSentinels = { -999.25, -9999.0, -999.0 };
    private static readonly HashSet<string> BuiltInStringSentinels = new(StringComparer.OrdinalIgnoreCase)
    {
        "-999.25", "-9999", "-999"
    };

    public static readonly string[] RequiredTimeLogChannels =
    {
        "DATETIME", "DEPTH", "HKLD", "RPM", "SPPA", "BPOS", "CIRC", "STOR", "HDTH"
    };

    public static readonly string[] RequiredDepthLogChannels =
    {
        "DEPTH"
    };

    // Data-driven channel validation table:
    // - DEPTH and DATETIME never allow null/sentinel in either Stage 1 or Stage 2.
    // - Physical channels where negative values are physically invalid restrict < 0.
    // - BPOS (block position zero-offset) and CIRC (vendor flow/circulation signals) remain permissive by default.
    private static readonly Dictionary<string, ChannelRule> KnownChannelRules =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["DATETIME"] = new(ChannelDataType.DateTime, AllowsNegative: true, AllowsNullOrSentinelInStage2: false),

            // Mandatory index channel (always non-negative, never allows null/sentinel)
            ["DEPTH"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: false),

            // Known numeric channels where negative values are invalid
            ["HKLD"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["RPM"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["SPPA"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["PRESS"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["PUMP"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["TORQ"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["TQA"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["WOB"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["GAMMA"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["GR"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["STOR"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),
            ["HDTH"] = new(ChannelDataType.Numeric, AllowsNegative: false, AllowsNullOrSentinelInStage2: true),

            // Known numeric channels allowing negative values by default (domain-permissive / calibration offsets)
            ["BPOS"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["CIRC"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),

            // Additional common numeric drilling/petrophysical channels
            ["ROP"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["ROPA"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["FLOW"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["FLOWIN"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["FLOWOUT"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["CALI"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SONIC"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SRPM"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["TRPM"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["WEIGHT"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["TVD"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["BITDEP"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["MUDWT"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["MWIN"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["MWOUT"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["ECD"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["TEMP"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["MSE"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SPM"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SPM1"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SPM2"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["SPM3"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["FLOW_IN"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true),
            ["FLOW_OUT"] = new(ChannelDataType.Numeric, AllowsNegative: true, AllowsNullOrSentinelInStage2: true)
        };

    private static readonly Dictionary<string, string> ChannelAliases =
        new(StringComparer.OrdinalIgnoreCase)
        {
            ["DATETIME"] = "DATETIME",
            ["DATE_TIME"] = "DATETIME",
            ["DATE TIME"] = "DATETIME",
            ["TIMESTAMP"] = "DATETIME",
            ["TIME_STAMP"] = "DATETIME",
            ["LOG_TIME"] = "DATETIME",

            ["DEPTH"] = "DEPTH",
            ["DEPT"] = "DEPTH",
            ["DMEA"] = "DEPTH",
            ["MD"] = "DEPTH",
            ["MEASUREDDEPTH"] = "DEPTH",
            ["MEASURED DEPTH"] = "DEPTH",
            ["MEASURED_DEPTH"] = "DEPTH",

            ["HKLD"] = "HKLD",
            ["HOOKLOAD"] = "HKLD",
            ["HOOK LOAD"] = "HKLD",
            ["HOOK_LOAD"] = "HKLD",

            ["RPM"] = "RPM",
            ["ROTARY SPEED"] = "RPM",
            ["ROTARY_SPEED"] = "RPM",

            ["SPPA"] = "SPPA",
            ["SPP"] = "SPPA",
            ["PUMP PRESSURE"] = "SPPA",
            ["PUMP_PRESSURE"] = "SPPA",
            ["STANDPIPE PRESSURE"] = "SPPA",
            ["STANDPIPE_PRESSURE"] = "SPPA",

            ["BPOS"] = "BPOS",
            ["BLOCK POSITION"] = "BPOS",
            ["BLOCK_POSITION"] = "BPOS",
            ["BLOCK POS"] = "BPOS",
            ["BLOCK_POS"] = "BPOS",
            ["BLKPOS"] = "BPOS",

            ["CIRC"] = "CIRC",
            ["CIRCULATION"] = "CIRC",

            ["STOR"] = "STOR",
            ["SURFACE TORQUE"] = "STOR",
            ["SURFACE_TORQUE"] = "STOR",

            ["TORQ"] = "TORQ",
            ["TORQUE"] = "TORQ",

            ["HDTH"] = "HDTH",
            ["HOLE DEPTH"] = "HDTH",
            ["HOLE_DEPTH"] = "HDTH",
            ["HOLEDEPTH"] = "HDTH",

            ["GAMMA"] = "GAMMA",
            ["GAMMARAY"] = "GAMMA",
            ["GAMMA RAY"] = "GAMMA",
            ["GAMMA_RAY"] = "GAMMA",

            ["WOB"] = "WOB",
            ["WEIGHT ON BIT"] = "WOB",
            ["WEIGHT_ON_BIT"] = "WOB",

            ["ROP"] = "ROP",
            ["RATE OF PENETRATION"] = "ROP",
            ["RATE_OF_PENETRATION"] = "ROP",

            ["FLOW"] = "FLOW",
            ["FLOW RATE"] = "FLOWIN",
            ["FLOW_RATE"] = "FLOWIN"
        };

    private static readonly HashSet<string> RecognizedNumericCurveUnits = new(StringComparer.OrdinalIgnoreCase)
    {
        "M", "FT", "FEET", "IN", "MM", "CM", "KM",
        "PSI", "KPA", "MPA", "BAR",
        "RPM", "RPS", "SPM",
        "KLB", "KLBS", "KLBF", "LB", "LBS", "N", "KN", "TON", "TONS", "MT",
        "KNM", "KN.M", "KN-M", "FT-LB", "FT-LBF", "FT.LB", "FT.LBS", "FTLB", "FTLBS",
        "GAPI", "API",
        "DEG", "DEGREES", "DEG/HR", "DEG/100FT", "DEG/30M",
        "GPM", "LPM", "M3/MIN", "BBL/MIN", "M3/HR",
        "M/HR", "FT/HR", "M/H", "FT/H", "M/MIN", "FT/MIN",
        "PPG", "SG", "G/CC", "G/CM3", "KG/M3",
        "DEGF", "DEGC", "F", "C", "K",
        "SEC", "S", "MS", "MIN", "HR",
        "%", "PCT", "PERCENT",
        "OHMM", "OHM-M", "US/FT", "PU", "V/V", "MV", "V", "MA", "A", "HZ"
    };

    private static readonly HashSet<string> RecognizedTextUnitsOrTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "TEXT", "STR", "STRING", "STRING16", "STRING40", "VARCHAR", "CHAR", "ALPHA",
        "SYSTEM.STRING", "SYSTEM.STRING16", "SYSTEM.STRING40", "{S}", "{A}"
    };

    private static readonly HashSet<string> ExplicitNumericTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DOUBLE", "FLOAT", "REAL", "DECIMAL", "NUMERIC", "INT", "INT32", "INT64",
        "LONG", "SHORT", "SINGLE", "NUMBER",
        "SYSTEM.DOUBLE", "SYSTEM.FLOAT", "SYSTEM.SINGLE", "SYSTEM.DECIMAL", "SYSTEM.INT32", "SYSTEM.INT64"
    };

    private static readonly HashSet<string> ExplicitDateTimeTypeNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "DATETIME", "DATE TIME", "DATE_TIME", "TIMESTAMP", "SYSTEM.DATETIME"
    };

    private static readonly HashSet<string> RecognizedVariationSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "AVG", "MIN", "MAX", "MEAN", "MEDIAN", "STD", "RAW", "FILT", "FILTERED",
        "CAL", "CALIBRATED", "CORR", "CORRECTED", "SMOOTH", "SMOOTHED", "INST", "TOTAL",
        "SURF", "SURFACE"
    };

    public static IReadOnlyList<string> GetRequiredChannels(bool isTimeLog)
        => isTimeLog ? RequiredTimeLogChannels : RequiredDepthLogChannels;

    /// <summary>
    /// Resolves any source header, alias, or sensor variation (e.g., "HKLD_1", "RPM#2", "DEPT", "Measured Depth")
    /// to its canonical channel key, or normalized uppercase identifier if unknown.
    /// </summary>
    public static string ResolveChannelKey(string? name)
    {
        if (string.IsNullOrWhiteSpace(name))
            return string.Empty;

        string normalized = name.Trim().ToUpperInvariant();

        if (ChannelAliases.TryGetValue(normalized, out var exactAlias))
            return exactAlias;

        if (KnownChannelRules.ContainsKey(normalized))
            return normalized;

        // Check suffix/variation patterns: e.g. HKLD#1, RPM_2, SPPA_AVG
        int hashIdx = normalized.IndexOf('#');
        if (hashIdx > 0)
        {
            string beforeHash = normalized.Substring(0, hashIdx).Trim();
            if (ChannelAliases.TryGetValue(beforeHash, out var hashAlias))
                return hashAlias;
            if (KnownChannelRules.ContainsKey(beforeHash))
                return beforeHash;
        }

        int underscoreIdx = normalized.IndexOf('_');
        if (underscoreIdx > 0)
        {
            string firstSegment = normalized.Substring(0, underscoreIdx).Trim();
            string suffixSegment = normalized.Substring(underscoreIdx + 1).Trim();
            if (IsVariationSuffix(suffixSegment))
            {
                if (ChannelAliases.TryGetValue(firstSegment, out var prefixAlias))
                    return prefixAlias;
                if (KnownChannelRules.ContainsKey(firstSegment))
                    return firstSegment;
            }
        }

        // Also try sanitized uppercase (handles non-alphanumeric separators like "HKLD (klbs)" or "RPM-1")
        string cleaned = Regex.Replace(normalized, @"[^A-Z0-9]+", "_").Trim('_');
        if (!string.IsNullOrEmpty(cleaned))
        {
            if (ChannelAliases.TryGetValue(cleaned, out var cleanedAlias))
                return cleanedAlias;
            if (KnownChannelRules.ContainsKey(cleaned))
                return cleaned;

            int cleanedUnd = cleaned.IndexOf('_');
            if (cleanedUnd > 0)
            {
                string prefix = cleaned.Substring(0, cleanedUnd);
                string cleanedSuffix = cleaned.Substring(cleanedUnd + 1);
                if (IsVariationSuffix(cleanedSuffix))
                {
                    if (ChannelAliases.TryGetValue(prefix, out var cleanedPrefixAlias))
                        return cleanedPrefixAlias;
                    if (KnownChannelRules.ContainsKey(prefix))
                        return prefix;
                }
            }
        }

        return normalized;
    }

    private static bool IsVariationSuffix(string suffix)
    {
        if (string.IsNullOrWhiteSpace(suffix))
            return false;

        string trimmed = suffix.Trim().Trim('#', '_', ' ');
        if (string.IsNullOrEmpty(trimmed))
            return false;

        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out _))
            return true;

        return RecognizedVariationSuffixes.Contains(trimmed) || RecognizedNumericCurveUnits.Contains(trimmed);
    }

    public static bool IsKnownNumericChannel(string? channelName)
    {
        string key = ResolveChannelKey(channelName);
        return KnownChannelRules.TryGetValue(key, out var rule) && rule.DataType == ChannelDataType.Numeric;
    }

    public static bool IsNumeric(string? channelName) => IsKnownNumericChannel(channelName);

    public static bool IsMandatory(string? channelName, bool isTimeLog)
    {
        string key = ResolveChannelKey(channelName);
        if (key.Equals("DEPTH", StringComparison.OrdinalIgnoreCase))
            return true;

        return isTimeLog && key.Equals("DATETIME", StringComparison.OrdinalIgnoreCase);
    }

    public static bool AllowsNegative(string? channelName)
    {
        string key = ResolveChannelKey(channelName);
        return !KnownChannelRules.TryGetValue(key, out var rule) || rule.AllowsNegative;
    }

    /// <summary>
    /// Mandatory channels DEPTH and DATETIME never allow null or sentinel values in either Stage 1 or Stage 2.
    /// Optional measurement channels return true for Stage 2 row-level tolerance.
    /// </summary>
    public static bool AllowsNullOrSentinel(string? channelName)
    {
        string key = ResolveChannelKey(channelName);
        if (key.Equals("DEPTH", StringComparison.OrdinalIgnoreCase) ||
            key.Equals("DATETIME", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !KnownChannelRules.TryGetValue(key, out var rule) || rule.AllowsNullOrSentinelInStage2;
    }

    public static IReadOnlyList<string> BuildNullTokens(string? fileNullValue)
    {
        if (string.IsNullOrWhiteSpace(fileNullValue))
            return Array.Empty<string>();

        return new[] { fileNullValue.Trim() };
    }

    public static bool IsNullOrSentinel(string? rawValue, IReadOnlyCollection<string>? nullTokens = null)
        => string.IsNullOrWhiteSpace(rawValue) || IsSentinelOnly(rawValue, nullTokens);

    public static bool IsSentinelOnly(string? rawValue, IReadOnlyCollection<string>? nullTokens = null)
    {
        if (string.IsNullOrWhiteSpace(rawValue))
            return false;

        string trimmed = rawValue.Trim();

        if (BuiltInStringSentinels.Contains(trimmed))
            return true;

        if (nullTokens != null)
        {
            foreach (var token in nullTokens)
            {
                if (!string.IsNullOrWhiteSpace(token) &&
                    string.Equals(trimmed, token.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        if (double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double parsed) &&
            double.IsFinite(parsed))
        {
            foreach (double sentinel in BuiltInNumericSentinels)
            {
                if (Math.Abs(parsed - sentinel) < 0.0001)
                    return true;
            }

            if (nullTokens != null)
            {
                foreach (var token in nullTokens)
                {
                    if (!string.IsNullOrWhiteSpace(token) &&
                        double.TryParse(token.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double tokenNum) &&
                        double.IsFinite(tokenNum) &&
                        Math.Abs(parsed - tokenNum) < 0.0001)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Validates a numeric cell value in the exact required order:
    /// 1. null/blank/whitespace -> Missing (IsSentinel: false)
    /// 2. built-in and file-specific sentinels -> Missing (IsSentinel: true, checked BEFORE negative rule!)
    /// 3. double.TryParse(NumberStyles.Float, InvariantCulture) -> invalid if false
    /// 4. double.IsFinite -> invalid if false (NaN / Infinity / -Infinity)
    /// 5. Channel-specific negative restriction -> InvalidNegative if negative and disallowed
    /// </summary>
    public static NumericValidationResult TryValidateNumeric(
        string? raw,
        string? channelName,
        IReadOnlyCollection<string>? nullTokens = null)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return new NumericValidationResult(NumericValidationStatus.Missing, null, IsSentinel: false);

        if (IsSentinelOnly(raw, nullTokens))
            return new NumericValidationResult(NumericValidationStatus.Missing, null, IsSentinel: true);

        string trimmed = raw.Trim();
        if (!double.TryParse(trimmed, NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            return new NumericValidationResult(NumericValidationStatus.InvalidFormatOrNonFinite, null);

        if (!double.IsFinite(value))
            return new NumericValidationResult(NumericValidationStatus.InvalidFormatOrNonFinite, null);

        if (!AllowsNegative(channelName) && value < 0.0)
            return new NumericValidationResult(NumericValidationStatus.InvalidNegative, value);

        return new NumericValidationResult(NumericValidationStatus.Valid, value);
    }

    public static ChannelDataType ClassifyColumn(
        string sourceHeader,
        string? mappedChannel,
        string? explicitMappingDataType = null,
        string? existingDbColumnType = null,
        DepthLogMetadata? fileMetadata = null,
        bool isTimeLogContext = false)
    {
        bool hasExplicitTarget = !string.IsNullOrWhiteSpace(mappedChannel) &&
                                 !mappedChannel.Equals("Dynamic (New Column)", StringComparison.OrdinalIgnoreCase);
        string effectiveName = hasExplicitTarget ? mappedChannel! : sourceHeader;
        string canonicalKey = ResolveChannelKey(effectiveName);
        string sourceCanonicalKey = ResolveChannelKey(sourceHeader);

        // 1. DateTime targets / explicit DateTime declarations
        if (canonicalKey.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) ||
            (isTimeLogContext && (effectiveName.Equals("DATE_TIME", StringComparison.OrdinalIgnoreCase) ||
                                  effectiveName.Equals("TIME", StringComparison.OrdinalIgnoreCase) ||
                                  effectiveName.Equals("DATE", StringComparison.OrdinalIgnoreCase))))
        {
            return ChannelDataType.DateTime;
        }

        if (!string.IsNullOrWhiteSpace(explicitMappingDataType) &&
            ExplicitDateTimeTypeNames.Contains(explicitMappingDataType.Trim()))
        {
            return ChannelDataType.DateTime;
        }

        // 2. Known drilling numeric channels remain Numeric regardless of incoming text or legacy tags
        if (IsKnownNumericChannel(canonicalKey) || (!hasExplicitTarget && IsKnownNumericChannel(sourceCanonicalKey)))
        {
            return ChannelDataType.Numeric;
        }

        // 3. Explicit declared mapping metadata (if provided on ChannelMapping)
        if (!string.IsNullOrWhiteSpace(explicitMappingDataType))
        {
            string trimmedType = explicitMappingDataType.Trim();
            if (IsExplicitTextType(trimmedType))
                return ChannelDataType.Text;
            if (ExplicitNumericTypeNames.Contains(trimmedType))
                return ChannelDataType.Numeric;
        }

        // 4. File curve metadata (WITSML typeLogData / LAS units)
        if (fileMetadata != null)
        {
            if (TryGetCaseInsensitive(fileMetadata.CurveDataTypes, sourceHeader, out var metaType) ||
                (hasExplicitTarget && TryGetCaseInsensitive(fileMetadata.CurveDataTypes, effectiveName, out metaType)))
            {
                string trimmedMetaType = metaType.Trim();
                if (ExplicitDateTimeTypeNames.Contains(trimmedMetaType))
                    return ChannelDataType.DateTime;
                if (IsExplicitTextType(trimmedMetaType))
                    return ChannelDataType.Text;
                if (ExplicitNumericTypeNames.Contains(trimmedMetaType))
                    return ChannelDataType.Numeric;
            }

            if (TryGetCaseInsensitive(fileMetadata.CurveUnits, sourceHeader, out var unit) ||
                (hasExplicitTarget && TryGetCaseInsensitive(fileMetadata.CurveUnits, effectiveName, out unit)))
            {
                string trimmedUnit = unit.Trim();
                if (RecognizedTextUnitsOrTypes.Contains(trimmedUnit))
                    return ChannelDataType.Text;
                if (RecognizedNumericCurveUnits.Contains(trimmedUnit))
                    return ChannelDataType.Numeric;
            }
        }

        // 5. Explicit text column declarations in existing database schema (VARCHAR / TEXT / STRING)
        if (IsExplicitTextType(existingDbColumnType))
            return ChannelDataType.Text;

        // 6. Unknown columns without numeric metadata fail open to Text (never sampled from row values)
        return ChannelDataType.Text;
    }

    public static string GetLogChannelDataTypeString(ChannelDataType dataType) => dataType switch
    {
        ChannelDataType.DateTime => "DateTime",
        ChannelDataType.Numeric => "Double",
        _ => "String"
    };

    public static bool HeaderMatchesChannel(string? header, string targetChannel)
    {
        if (string.IsNullOrWhiteSpace(header) || string.IsNullOrWhiteSpace(targetChannel))
            return false;

        string targetKey = ResolveChannelKey(targetChannel);
        if (header.Equals(targetChannel, StringComparison.OrdinalIgnoreCase) ||
            header.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string headerKey = ResolveChannelKey(header);
        if (!string.IsNullOrEmpty(headerKey) &&
            headerKey.Equals(targetKey, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return header.StartsWith(targetChannel + "_", StringComparison.OrdinalIgnoreCase) ||
               header.StartsWith(targetChannel + "#", StringComparison.OrdinalIgnoreCase) ||
               header.StartsWith(targetKey + "_", StringComparison.OrdinalIgnoreCase) ||
               header.StartsWith(targetKey + "#", StringComparison.OrdinalIgnoreCase);
    }

    public static int ResolveHeaderIndex(IReadOnlyList<string> headers, string? sourceHeaderOrIndex)
    {
        if (headers == null || string.IsNullOrWhiteSpace(sourceHeaderOrIndex))
            return -1;

        for (int i = 0; i < headers.Count; i++)
        {
            if (string.Equals(headers[i], sourceHeaderOrIndex, StringComparison.OrdinalIgnoreCase))
                return i;
        }

        if (sourceHeaderOrIndex.StartsWith("#", StringComparison.Ordinal) &&
            int.TryParse(sourceHeaderOrIndex.Substring(1), NumberStyles.Integer, CultureInfo.InvariantCulture, out int colIdx) &&
            colIdx >= 0)
        {
            return colIdx;
        }

        return -1;
    }

    public static ColumnPlan BuildColumnPlan(
        string sourceHeader,
        string dbColumnName,
        int sourceIndex,
        string? mappedChannel,
        string? explicitMappingDataType = null,
        string? existingDbColumnType = null,
        DepthLogMetadata? fileMetadata = null,
        bool isTimeLogContext = false)
    {
        bool hasExplicitTarget = !string.IsNullOrWhiteSpace(mappedChannel) &&
                                 !mappedChannel.Equals("Dynamic (New Column)", StringComparison.OrdinalIgnoreCase);
        string effectiveName = hasExplicitTarget ? mappedChannel! : sourceHeader;
        string canonicalKey = ResolveChannelKey(effectiveName);
        ChannelDataType dataType = ClassifyColumn(
            sourceHeader,
            mappedChannel,
            explicitMappingDataType,
            existingDbColumnType,
            fileMetadata,
            isTimeLogContext);

        return new ColumnPlan
        {
            SourceHeader = sourceHeader,
            DbColumnName = dbColumnName,
            CanonicalKey = canonicalKey,
            SourceIndex = sourceIndex,
            DataType = dataType,
            IsMandatory = IsMandatory(canonicalKey, isTimeLogContext),
            AllowsNegative = dataType != ChannelDataType.Numeric || AllowsNegative(canonicalKey),
            AllowsNullOrSentinel = dataType == ChannelDataType.Text || AllowsNullOrSentinel(canonicalKey)
        };
    }

    /// <summary>
    /// Computes the Stage 2 QC summary once using a single consistent rounding rule.
    /// Zero data rows yields NullableScore = null (no 100% default and no divide-by-zero).
    /// </summary>
    public static QcScoreSummary ComputeQcSummary(int totalRows, int validRows)
    {
        if (totalRows <= 0)
            return QcScoreSummary.Empty;

        double raw = (double)validRows / totalRows * 100.0;
        double rounded = Math.Round(raw, 1, MidpointRounding.AwayFromZero);
        return new QcScoreSummary(rounded, rounded);
    }

    public static string FormatQcDescription(double? qcScore, DateTime timestamp)
    {
        string qcText = qcScore.HasValue
            ? $"{qcScore.Value.ToString("0.0", CultureInfo.InvariantCulture)}%"
            : "N/A";
        return $"QC: {qcText} • {timestamp:dd-MM-yyyy hh:mm tt}";
    }

    public static double? TryParseQcFromDescription(string? description)
    {
        if (string.IsNullOrWhiteSpace(description))
            return null;

        var match = QcDescriptionRegex.Match(description);
        if (match.Success &&
            double.TryParse(match.Groups[1].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double score) &&
            double.IsFinite(score))
        {
            return score;
        }

        return null;
    }

    private static bool IsExplicitTextType(string? sqlOrLogType)
    {
        if (string.IsNullOrWhiteSpace(sqlOrLogType))
            return false;

        string upper = sqlOrLogType.Trim().ToUpperInvariant();
        if (RecognizedTextUnitsOrTypes.Contains(upper))
            return true;

        return upper.StartsWith("VARCHAR", StringComparison.Ordinal) ||
               upper.StartsWith("NVARCHAR", StringComparison.Ordinal) ||
               upper.StartsWith("CHAR", StringComparison.Ordinal) ||
               upper.StartsWith("NCHAR", StringComparison.Ordinal) ||
               upper.Equals("TEXT", StringComparison.Ordinal) ||
               upper.Equals("CLOB", StringComparison.Ordinal);
    }

    private static bool TryGetCaseInsensitive(
        IReadOnlyDictionary<string, string>? dict,
        string key,
        out string value)
    {
        value = string.Empty;
        if (dict == null || string.IsNullOrWhiteSpace(key))
            return false;

        if (dict.TryGetValue(key, out var direct) && !string.IsNullOrWhiteSpace(direct))
        {
            value = direct;
            return true;
        }

        foreach (var kvp in dict)
        {
            if (kvp.Key.Equals(key, StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(kvp.Value))
            {
                value = kvp.Value;
                return true;
            }
        }

        return false;
    }

    public static bool IsDateTimeSentinel(
        string[] tokens,
        TimeLogDateTimeOptions? options,
        IReadOnlyCollection<string>? nullTokens = null)
    {
        if (options == null || tokens == null || tokens.Length == 0)
            return false;

        if (options.IsDatetimeInSeperatorColumn)
        {
            if (options.ResolvedDateColIdx.HasValue && options.ResolvedTimeColIdx.HasValue)
            {
                string? resDate = GetTokenSafe(tokens, options.ResolvedDateColIdx.Value);
                string? resTime = GetTokenSafe(tokens, options.ResolvedTimeColIdx.Value);
                return IsNullOrSentinel(resDate, nullTokens) || IsNullOrSentinel(resTime, nullTokens);
            }

            string? dRaw = options.DateColNo.HasValue ? GetTokenSafe(tokens, options.DateColNo.Value) : null;
            string? tRaw = options.TimeColNo.HasValue ? GetTokenSafe(tokens, options.TimeColNo.Value) : null;
            return (dRaw != null && IsExplicitSentinelText(dRaw, nullTokens)) ||
                   (tRaw != null && IsExplicitSentinelText(tRaw, nullTokens));
        }

        int singleIdx = options.SingleDateTimeColIdx >= 0
            ? options.SingleDateTimeColIdx
            : (options.DateColNo ?? -1);
        string? rawSingle = GetTokenSafe(tokens, singleIdx);
        return IsNullOrSentinel(rawSingle, nullTokens);
    }

    private static bool IsExplicitSentinelText(string raw, IReadOnlyCollection<string>? nullTokens)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return false;

        string trimmed = raw.Trim();
        if (trimmed == "-999.25" || trimmed == "-9999" || trimmed == "-999")
            return true;

        return nullTokens != null && nullTokens.Any(t => !string.IsNullOrWhiteSpace(t) && string.Equals(trimmed, t.Trim(), StringComparison.OrdinalIgnoreCase));
    }

    private static string? GetTokenSafe(string[] tokens, int idx)
        => idx >= 0 && idx < tokens.Length ? tokens[idx] : null;
}

/// <summary>
/// Stage 2 shared row-level QC evaluator used by all streaming import and update paths.
/// Uses pre-built ColumnPlan instances (no per-row metadata lookups or string splitting for rules).
/// </summary>
public static class RowQcEvaluator
{
    // Intentional design difference vs Stage 1:
    // - Stage 1 treats missing/sentinel values in any mapped required channel as invalid to measure completeness.
    // - Stage 2 rejects missing/sentinel values in mandatory index channels (DATETIME, DEPTH) while allowing
    //   null/sentinel values in optional measurement channels so valid drilling rows are not penalized for
    //   unaffected sensor dropouts.
    public static RowEvaluationResult EvaluateRow(
        string[] tokens,
        IReadOnlyList<ColumnPlan> columnPlans,
        IReadOnlyCollection<string>? nullTokens = null,
        TimeLogDateTimeOptions? dateTimeOptions = null,
        bool requireDateTime = false,
        bool requireDepth = false,
        string? primaryDateTimeRaw = null)
    {
        bool isRowValid = true;
        bool hasValidDateTime = false;
        DateTime parsedDateTime = default;
        string? formattedDateTime = null;

        if (requireDateTime)
        {
            if (dateTimeOptions != null)
            {
                if (ChannelValidationPolicy.IsDateTimeSentinel(tokens, dateTimeOptions, nullTokens))
                {
                    isRowValid = false;
                }
                else if (TimeLogDateTimeParser.TryParse(tokens, dateTimeOptions, out parsedDateTime, out formattedDateTime) &&
                         !string.IsNullOrEmpty(formattedDateTime))
                {
                    hasValidDateTime = true;
                }
                else
                {
                    isRowValid = false;
                }
            }
            else if (!string.IsNullOrWhiteSpace(primaryDateTimeRaw) &&
                     !ChannelValidationPolicy.IsNullOrSentinel(primaryDateTimeRaw, nullTokens) &&
                     TimeLogDateTimeParser.TryParse(new[] { primaryDateTimeRaw }, new TimeLogDateTimeOptions { SingleDateTimeColIdx = 0, DateFormat = DateFormatType.ISOFormat }, out parsedDateTime, out formattedDateTime))
            {
                hasValidDateTime = true;
            }
            else
            {
                isRowValid = false;
            }
        }

        bool hasValidPrimaryDepth = false;
        double? primaryDepth = null;
        var paramValues = new object?[columnPlans.Count];

        for (int i = 0; i < columnPlans.Count; i++)
        {
            ColumnPlan plan = columnPlans[i];

            if (plan.IsDateTimeColumn)
            {
                if (plan.DbColumnName.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) && formattedDateTime != null)
                {
                    paramValues[i] = formattedDateTime;
                }
                else if (formattedDateTime != null && plan.SourceIndex < 0)
                {
                    paramValues[i] = formattedDateTime;
                }
                else
                {
                    string? rawDt = GetToken(tokens, plan.SourceIndex);
                    if (ChannelValidationPolicy.IsNullOrSentinel(rawDt, nullTokens))
                    {
                        paramValues[i] = DBNull.Value;
                        if (!plan.AllowsNullOrSentinel)
                            isRowValid = false;
                    }
                    else
                    {
                        paramValues[i] = rawDt!.Trim();
                        if (!requireDateTime && formattedDateTime == null)
                        {
                            formattedDateTime = rawDt.Trim();
                        }
                    }
                }
                continue;
            }

            string? rawVal = GetToken(tokens, plan.SourceIndex);

            if (!plan.IsNumeric)
            {
                // Legitimate text columns (REMARKS, STATUS, COMMENTS, unknown text columns) are stored
                // as-is without numeric parsing and never affect row QC validity.
                paramValues[i] = string.IsNullOrWhiteSpace(rawVal) ? DBNull.Value : rawVal.Trim();
                continue;
            }

            NumericValidationResult numResult = ChannelValidationPolicy.TryValidateNumeric(rawVal, plan.CanonicalKey, nullTokens);
            switch (numResult.Status)
            {
                case NumericValidationStatus.Valid:
                    double validVal = numResult.Value!.Value;
                    paramValues[i] = validVal;
                    if (plan.IsDepthColumn && !hasValidPrimaryDepth)
                    {
                        hasValidPrimaryDepth = true;
                        primaryDepth = validVal;
                    }
                    break;

                case NumericValidationStatus.Missing:
                    paramValues[i] = DBNull.Value;
                    if (!plan.AllowsNullOrSentinel)
                        isRowValid = false;
                    break;

                case NumericValidationStatus.InvalidNegative:
                    // Valid finite double violating channel negative rule: persist value when row is inserted, mark row invalid.
                    paramValues[i] = numResult.Value!.Value;
                    isRowValid = false;
                    break;

                case NumericValidationStatus.InvalidFormatOrNonFinite:
                default:
                    // Known numeric channel with non-numeric/non-finite token: never reclassify to text; flag row invalid.
                    paramValues[i] = string.IsNullOrWhiteSpace(rawVal) ? DBNull.Value : rawVal.Trim();
                    isRowValid = false;
                    break;
            }
        }

        if (requireDepth && !hasValidPrimaryDepth)
            isRowValid = false;

        return new RowEvaluationResult
        {
            IsRowValid = isRowValid,
            HasValidDateTime = hasValidDateTime,
            ParsedDateTime = parsedDateTime,
            FormattedDateTime = formattedDateTime,
            HasValidPrimaryDepth = hasValidPrimaryDepth,
            PrimaryDepth = primaryDepth,
            ParameterValues = paramValues
        };
    }

    private static string? GetToken(string[] tokens, int idx)
        => idx >= 0 && idx < tokens.Length ? tokens[idx] : null;
}
