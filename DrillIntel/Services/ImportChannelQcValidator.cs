using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using DrillIntel.Data;
using DrillIntel.Data.Objects.DataObjects.Models.Common;
using DrillIntel.Models;
using DrillIntel.Services.Readers;

namespace DrillIntel.Services;

public sealed record ImportChannelQcEntry(
    string Mnemonic,
    string DisplayName,
    string? SourceColumn,
    bool IsMapped,
    int ValidRows,
    int TotalRows,
    double QcPercent,
    bool Passed,
    string? Note = null);

public sealed record ImportChannelQcValidationResult(
    bool IsValid,
    int TotalRows,
    double MinRequiredQcPercent,
    bool RequireAllChannelsMapped,
    IReadOnlyList<ImportChannelQcEntry> ChannelResults,
    string? ErrorMessage = null)
{
    public IReadOnlyList<ImportChannelQcEntry> FailingChannels =>
        ChannelResults.Where(c => !c.Passed).ToList();

    public string BuildFailureMessage()
    {
        if (IsValid) return string.Empty;
        if (!string.IsNullOrWhiteSpace(ErrorMessage)) return ErrorMessage;

        var sb = new StringBuilder();
        string comparator = MinRequiredQcPercent >= 100.0 ? "100%" : $"at least {MinRequiredQcPercent:0.##}%";
        sb.AppendLine($"Import blocked: Required channel QC must be {comparator} (configurable in System Settings).");
        sb.AppendLine();
        sb.AppendLine($"Failing required channels (across {TotalRows:N0} data rows):");

        foreach (var ch in FailingChannels)
        {
            if (!ch.IsMapped)
            {
                sb.AppendLine($"• {ch.Mnemonic} ({ch.DisplayName}): 0.00% — Not mapped in source file");
            }
            else
            {
                sb.AppendLine($"• {ch.Mnemonic} ({ch.DisplayName}) [{ch.SourceColumn}]: {ch.QcPercent:F2}% ({ch.ValidRows:N0} / {ch.TotalRows:N0} valid)");
            }
        }

        return sb.ToString().TrimEnd();
    }
}

public sealed record ImportQcPolicy(double MinChannelQcPercent, bool RequireAllChannelsMapped);

/// <summary>
/// Validates per-channel data quality (QC%) for required TimeLog and DepthLog channels
/// before creating database tables or importing rows.
/// </summary>
public static class ImportChannelQcValidator
{
    public const double DefaultMinChannelQcPercent = 98.0;

    public static ImportQcPolicy LoadPolicy(IDataServiceDIntel? settingsDataService)
    {
        double minQc = DefaultMinChannelQcPercent;
        bool requireAllMapped = false;

        if (settingsDataService != null)
        {
            try
            {
                string rawQc = SystemSettings.getASetting(settingsDataService, SystemSettings.ImportMinChannelQcPercent);
                if (!string.IsNullOrWhiteSpace(rawQc) &&
                    double.TryParse(rawQc, NumberStyles.Any, CultureInfo.InvariantCulture, out double parsedQc))
                {
                    minQc = Math.Clamp(parsedQc, 0.0, 100.0);
                }

                string rawReqAll = SystemSettings.getASetting(settingsDataService, SystemSettings.ImportRequireAllChannelsMapped);
                if (!string.IsNullOrWhiteSpace(rawReqAll) && bool.TryParse(rawReqAll, out bool parsedReqAll))
                {
                    requireAllMapped = parsedReqAll;
                }
            }
            catch
            {
                // Keep defaults when settings table is unavailable
            }
        }

        return new ImportQcPolicy(minQc, requireAllMapped);
    }

    public static bool MeetsThreshold(double qcPercent, double minRequiredQcPercent)
    {
        if (minRequiredQcPercent <= 0.0) return true;
        return qcPercent >= minRequiredQcPercent;
    }

    public static Task<ImportChannelQcValidationResult> ValidateAsync(
        string filePath,
        ImportDataType dataType,
        IReadOnlyList<MappingChannels> requiredChannels,
        IReadOnlyList<ColumnMappingRow> columnMappings,
        int columnHeadingRow,
        int importFromRow,
        string delimiter = ",",
        string? worksheetName = null,
        TimeLogDateTimeOptions? dateTimeOptions = null,
        double minRequiredQcPercent = DefaultMinChannelQcPercent,
        bool requireAllChannelsMapped = false,
        IReadOnlyDictionary<string, string>? additionalResolvedMappings = null,
        bool skipUnmappedDateTime = false,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => Validate(
            filePath,
            dataType,
            requiredChannels,
            columnMappings,
            columnHeadingRow,
            importFromRow,
            delimiter,
            worksheetName,
            dateTimeOptions,
            minRequiredQcPercent,
            requireAllChannelsMapped,
            additionalResolvedMappings,
            skipUnmappedDateTime,
            cancellationToken), cancellationToken);
    }

    public static ImportChannelQcValidationResult Validate(
        string filePath,
        ImportDataType dataType,
        IReadOnlyList<MappingChannels> requiredChannels,
        IReadOnlyList<ColumnMappingRow> columnMappings,
        int columnHeadingRow,
        int importFromRow,
        string delimiter = ",",
        string? worksheetName = null,
        TimeLogDateTimeOptions? dateTimeOptions = null,
        double minRequiredQcPercent = DefaultMinChannelQcPercent,
        bool requireAllChannelsMapped = false,
        IReadOnlyDictionary<string, string>? additionalResolvedMappings = null,
        bool skipUnmappedDateTime = false,
        CancellationToken cancellationToken = default)
    {
        if (minRequiredQcPercent <= 0.0)
        {
            return new ImportChannelQcValidationResult(
                IsValid: true,
                TotalRows: 0,
                MinRequiredQcPercent: minRequiredQcPercent,
                RequireAllChannelsMapped: requireAllChannelsMapped,
                ChannelResults: Array.Empty<ImportChannelQcEntry>());
        }

        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            return new ImportChannelQcValidationResult(
                IsValid: false,
                TotalRows: 0,
                MinRequiredQcPercent: minRequiredQcPercent,
                RequireAllChannelsMapped: requireAllChannelsMapped,
                ChannelResults: Array.Empty<ImportChannelQcEntry>(),
                ErrorMessage: $"Import file not found: {filePath}");
        }

        var readers = new IDepthLogFormatReader[]
        {
            new LasDepthReader(),
            new WitsmlDepthReader(),
            new ExcelDepthReader(),
            new CsvDepthReader()
        };
        var reader = readers.FirstOrDefault(r => r.CanHandle(filePath)) ?? new CsvDepthReader();
        var metadata = reader.ExtractMetadata(filePath);
        var sourceHeaders = reader.GetHeaders(filePath, columnHeadingRow, worksheetName, delimiter);

        bool isTimeLog = dataType == ImportDataType.TimeLogData;
        TimeLogDateTimeOptions? effectiveDtOptions = null;

        if (isTimeLog)
        {
            effectiveDtOptions = CloneDateTimeOptions(dateTimeOptions);
            if (!effectiveDtOptions.IsDatetimeInSeperatorColumn &&
                effectiveDtOptions.DateColNo.HasValue &&
                effectiveDtOptions.TimeColNo.HasValue)
            {
                effectiveDtOptions.IsDatetimeInSeperatorColumn = true;
            }
            else if (!effectiveDtOptions.IsDatetimeInSeperatorColumn &&
                     (!effectiveDtOptions.DateColNo.HasValue || !effectiveDtOptions.TimeColNo.HasValue))
            {
                if (TimeLogDateTimeParser.TryDetectSeparateDateTimeColumns(sourceHeaders, out int dIdx, out int tIdx))
                {
                    effectiveDtOptions.IsDatetimeInSeperatorColumn = true;
                    effectiveDtOptions.DateColNo = dIdx;
                    effectiveDtOptions.TimeColNo = tIdx;
                }
            }

            if (effectiveDtOptions.IsDatetimeInSeperatorColumn)
            {
                var sampleRows = reader.GetPreviewRows(filePath, importFromRow, 20, worksheetName, delimiter);
                if (TimeLogDateTimeParser.TryResolveDateAndTimeHeaders(
                    sourceHeaders,
                    effectiveDtOptions.DateColNo,
                    effectiveDtOptions.TimeColNo,
                    out string? dateHeader,
                    out string? timeHeader,
                    out int rDateIdx,
                    out int rTimeIdx,
                    sampleRows,
                    effectiveDtOptions.DateFormat))
                {
                    effectiveDtOptions.ResolvedDateColIdx = rDateIdx;
                    effectiveDtOptions.ResolvedTimeColIdx = rTimeIdx;
                    effectiveDtOptions.DateColHeader = dateHeader;
                    effectiveDtOptions.TimeColHeader = timeHeader;
                }
            }
            else
            {
                string? dtSource = ResolveDateTimeSourceHeader(columnMappings, sourceHeaders, additionalResolvedMappings);
                if (!string.IsNullOrWhiteSpace(dtSource))
                {
                    effectiveDtOptions.SingleDateTimeColIdx = ChannelValidationPolicy.ResolveHeaderIndex(sourceHeaders, dtSource);
                }
            }
        }

        // Build per-channel inspection targets using shared ChannelValidationPolicy
        var nullTokens = ChannelValidationPolicy.BuildNullTokens(metadata?.NullValue);
        var targets = new List<(MappingChannels Channel, bool IsDateTime, bool IsMapped, string? SourceCol, int SourceIdx)>();

        foreach (var req in requiredChannels)
        {
            bool isDt = isTimeLog && ChannelValidationPolicy.ResolveChannelKey(req.Mnemonic).Equals("DATETIME", StringComparison.OrdinalIgnoreCase);
            if (isDt)
            {
                bool dtMapped = effectiveDtOptions != null &&
                                (effectiveDtOptions.IsDatetimeInSeperatorColumn
                                    ? (effectiveDtOptions.ResolvedDateColIdx >= 0 && effectiveDtOptions.ResolvedTimeColIdx >= 0)
                                    : effectiveDtOptions.SingleDateTimeColIdx >= 0);

                if (!dtMapped && !requireAllChannelsMapped && skipUnmappedDateTime)
                {
                    continue;
                }

                string? dtSourceLabel = null;
                if (effectiveDtOptions != null)
                {
                    dtSourceLabel = effectiveDtOptions.IsDatetimeInSeperatorColumn
                        ? $"{effectiveDtOptions.DateColHeader ?? "DATE"} + {effectiveDtOptions.TimeColHeader ?? "TIME"}"
                        : (effectiveDtOptions.SingleDateTimeColIdx >= 0 && effectiveDtOptions.SingleDateTimeColIdx < sourceHeaders.Count
                            ? sourceHeaders[effectiveDtOptions.SingleDateTimeColIdx]
                            : ResolveDateTimeSourceHeader(columnMappings, sourceHeaders, additionalResolvedMappings));
                }

                targets.Add((req, true, dtMapped, dtSourceLabel, effectiveDtOptions?.SingleDateTimeColIdx ?? -1));
                continue;
            }

            string? mappedSource = ResolveNumericSourceHeader(req.Mnemonic, columnMappings, additionalResolvedMappings);
            int srcIdx = !string.IsNullOrWhiteSpace(mappedSource)
                ? ChannelValidationPolicy.ResolveHeaderIndex(sourceHeaders, mappedSource)
                : -1;
            bool isMapped = srcIdx >= 0 && srcIdx < sourceHeaders.Count;

            bool isAlwaysMandatory = ChannelValidationPolicy.IsMandatory(req.Mnemonic, isTimeLog);
            if (!isMapped && !requireAllChannelsMapped && !isAlwaysMandatory)
            {
                continue;
            }

            targets.Add((req, false, isMapped, mappedSource, srcIdx));
        }

        var validCounts = new int[targets.Count];
        int totalRows = 0;

        foreach (var tokens in reader.StreamDataRows(filePath, importFromRow, worksheetName, delimiter, cancellationToken))
        {
            cancellationToken.ThrowIfCancellationRequested();
            totalRows++;

            for (int i = 0; i < targets.Count; i++)
            {
                var target = targets[i];
                if (!target.IsMapped)
                    continue;

                if (target.IsDateTime)
                {
                    if (effectiveDtOptions != null &&
                        !ChannelValidationPolicy.IsDateTimeSentinel(tokens, effectiveDtOptions, nullTokens) &&
                        TimeLogDateTimeParser.TryParse(tokens, effectiveDtOptions, out _, out _))
                    {
                        validCounts[i]++;
                    }
                    continue;
                }

                string? rawVal = target.SourceIdx >= 0 && target.SourceIdx < tokens.Length
                    ? tokens[target.SourceIdx]
                    : null;

                var numRes = ChannelValidationPolicy.TryValidateNumeric(rawVal, target.Channel.Mnemonic, nullTokens);
                if (numRes.IsValid ||
                    (numRes.IsSentinel && ChannelValidationPolicy.AllowsNullOrSentinel(target.Channel.Mnemonic)))
                {
                    validCounts[i]++;
                }
            }
        }

        if (totalRows == 0)
        {
            return new ImportChannelQcValidationResult(
                IsValid: false,
                TotalRows: 0,
                MinRequiredQcPercent: minRequiredQcPercent,
                RequireAllChannelsMapped: requireAllChannelsMapped,
                ChannelResults: Array.Empty<ImportChannelQcEntry>(),
                ErrorMessage: $"No data rows found starting from row {importFromRow}. Cannot validate channel QC.");
        }

        var entries = new List<ImportChannelQcEntry>(targets.Count);
        bool allPassed = true;

        for (int i = 0; i < targets.Count; i++)
        {
            var target = targets[i];
            int valid = target.IsMapped ? validCounts[i] : 0;
            double qcPercent = target.IsMapped ? (valid * 100.0 / totalRows) : 0.0;
            bool passed = target.IsMapped && MeetsThreshold(qcPercent, minRequiredQcPercent);
            if (!passed) allPassed = false;

            entries.Add(new ImportChannelQcEntry(
                Mnemonic: target.Channel.Mnemonic,
                DisplayName: target.Channel.ChannelName,
                SourceColumn: target.SourceCol,
                IsMapped: target.IsMapped,
                ValidRows: valid,
                TotalRows: totalRows,
                QcPercent: qcPercent,
                Passed: passed));
        }

        return new ImportChannelQcValidationResult(
            IsValid: allPassed,
            TotalRows: totalRows,
            MinRequiredQcPercent: minRequiredQcPercent,
            RequireAllChannelsMapped: requireAllChannelsMapped,
            ChannelResults: entries);
    }

    private static TimeLogDateTimeOptions CloneDateTimeOptions(TimeLogDateTimeOptions? source)
    {
        if (source == null) return new TimeLogDateTimeOptions();
        return new TimeLogDateTimeOptions
        {
            IsDatetimeInSeperatorColumn = source.IsDatetimeInSeperatorColumn,
            DatetimeSeparator = source.DatetimeSeparator,
            DateColNo = source.DateColNo,
            TimeColNo = source.TimeColNo,
            DateFormat = source.DateFormat,
            ResolvedDateColIdx = source.ResolvedDateColIdx,
            ResolvedTimeColIdx = source.ResolvedTimeColIdx,
            SingleDateTimeColIdx = source.SingleDateTimeColIdx,
            DateColHeader = source.DateColHeader,
            TimeColHeader = source.TimeColHeader
        };
    }

    private static string? ResolveDateTimeSourceHeader(
        IReadOnlyList<ColumnMappingRow> columnMappings,
        IReadOnlyList<string> sourceHeaders,
        IReadOnlyDictionary<string, string>? additionalResolvedMappings)
    {
        var mapped = columnMappings.FirstOrDefault(m =>
            (m.VuMaxColumnID.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) ||
             m.VuMaxColumnID.Equals("DATE_TIME", StringComparison.OrdinalIgnoreCase) ||
             m.VuMaxColumnID.Equals("TIME", StringComparison.OrdinalIgnoreCase) ||
             m.VuMaxColumnID.Equals("DATE", StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrWhiteSpace(m.SourceColumnName));

        if (mapped != null)
            return mapped.SourceColumnName;

        if (additionalResolvedMappings != null &&
            additionalResolvedMappings.TryGetValue("DATETIME", out var extraDt) &&
            !string.IsNullOrWhiteSpace(extraDt))
        {
            return extraDt;
        }

        return sourceHeaders.FirstOrDefault(h =>
            h.Equals("DATETIME", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("DATE_TIME", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("DATE TIME", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("TIME", StringComparison.OrdinalIgnoreCase) ||
            h.Equals("TIMESTAMP", StringComparison.OrdinalIgnoreCase));
    }

    private static string? ResolveNumericSourceHeader(
        string mnemonic,
        IReadOnlyList<ColumnMappingRow> columnMappings,
        IReadOnlyDictionary<string, string>? additionalResolvedMappings)
    {
        var mapped = columnMappings.FirstOrDefault(m =>
            m.VuMaxColumnID.Equals(mnemonic, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(m.SourceColumnName));

        if (mapped != null)
            return mapped.SourceColumnName;

        if (additionalResolvedMappings != null)
        {
            foreach (var kvp in additionalResolvedMappings)
            {
                if (ChannelValidationPolicy.HeaderMatchesChannel(kvp.Key, mnemonic) &&
                    !string.IsNullOrWhiteSpace(kvp.Value))
                {
                    return kvp.Value;
                }
            }
        }

        return null;
    }
}
