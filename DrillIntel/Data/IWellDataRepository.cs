using System;
using System.Collections.Generic;
using System.Data;
using System.Threading;
using System.Threading.Tasks;
using DrillIntel.Models;
using DrillIntel.Data.Objects.DataObjects.Models;

namespace DrillIntel.Data;

/// <summary>
/// Interface for well and log data operations.
/// Enables seamless transition of repository implementation to a separate class library/DLL.
/// </summary>
public interface IWellDataRepository
{
    Task InitializeDictionaryAsync();
    Task<List<AppChannelMapping>> GetChannelMappingsAsync();
    Task<List<VmxCurveDictionary>> GetCurveDictionariesAsync();
    Task LogTimeLogAsync(TimeLog log);
    Task LogDepthLogAsync(DepthLog log);
    Task<List<TimeLog>> GetTimeLogsAsync();
    Task<List<DepthLog>> GetDepthLogsAsync();
    Task<Well?> GetProjectWellAsync();
    Task SaveProjectWellAsync(Well well);
    Task<List<Wellbore>> GetWellboresAsync(string wellId);
    Task<List<Well>> GetWellsAsync();
    Task EnsureWellAsync(string wellName, string? fieldName = null);
    Task CreateDynamicTimelogTableAsync(string tableName, List<ChannelMapping> mappings);
    Task BulkInsertTimelogAsync(string tableName, DataTable data);
    Task<StreamImportResult> StreamImportDataAsync(
        string tableName,
        string filePath,
        List<ChannelMapping> mappings,
        IProgress<ImportProgressReport>? progress = null,
        CancellationToken cancellationToken = default);


    Task<StreamImportResult> StreamImportDataAsync(
        string tableName,
        string filePath,
        List<ChannelMapping> mappings,
        int columnHeadingRow,
        int importFromRow,
        string delimiter = ",",
        string? worksheetName = null,
        IProgress<ImportProgressReport>? progress = null,
        CancellationToken cancellationToken = default,
        DrillIntel.Services.TimeLogDateTimeOptions? dateTimeOptions = null);

    Task<List<string>> GetTableColumnsAsync(string tableName);

    Task<StreamImportResult> StreamUpdateDepthDataAsync(
        string tableName,
        string filePath,
        List<ChannelMapping> mappings,
        int columnHeadingRow,
        int importFromRow,
        string delimiter = ",",
        string? worksheetName = null,
        IProgress<ImportProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    Task<StreamImportResult> StreamUpdateTimeDataAsync(
        string tableName,
        string filePath,
        List<ChannelMapping> mappings,
        int columnHeadingRow,
        int importFromRow,
        string delimiter = ",",
        string? worksheetName = null,
        DrillIntel.Services.TimeLogDateTimeOptions? dateTimeOptions = null,
        UpdateMethodType updateMethod = UpdateMethodType.DateTimeComaparision,
        IProgress<ImportProgressReport>? progress = null,
        CancellationToken cancellationToken = default);

    Task<DataTable> GetLogDataTableAsync(string tableName, int limitRows = 1000);

    // --- [NEW LOGIC (TimeLog & LogChannel methods from DrillIntel.Data.Objects)] ---
    Task<TimeLog?> GetTimeLogAsync(string logId);
    Task<List<LogChannel>> GetLogChannelsAsync(string logId, string? dataTableName);
    Task SaveTimeLogAsync(TimeLog log, List<LogChannel> channels);
    Task DeleteTimeLogAsync(TimeLog log);

    // --- [NEW LOGIC (DepthLog & LogChannel methods from DrillIntel.Data.Objects)] ---
    Task<DepthLog?> GetDepthLogAsync(string logId);
    Task<List<LogChannel>> GetDepthLogChannelsAsync(string logId, string? dataTableName);
    Task SaveDepthLogAsync(DepthLog log, List<LogChannel> channels);
    Task DeleteDepthLogAsync(DepthLog log);
    Task<List<DepthLogOption>> GetDepthLogsForLinkingAsync(string? wellId = null, string? wellboreId = null, string? excludeLogId = null);

    // --- [OLD LOGIC (Legacy metadata methods maintained for backwards compatibility)] ---
    Task<TimeLogEditMetadata?> GetTimeLogEditMetadataAsync(string logId);
    Task<List<TimelogChannelItem>> GetTimeLogChannelsAsync(string logId, string? dataTableName);
    Task SaveTimeLogEditAsync(TimeLogEditMetadata metadata, List<TimelogChannelItem> channels);
    Task<List<WellOption>> GetWellsForLinkingAsync();
    Task<List<WellboreOption>> GetWellboresForLinkingAsync(string? wellId = null);
    Task<List<TimeLogOption>> GetTimeLogsForLinkingAsync(string? wellId = null, string? wellboreId = null, string? excludeLogId = null);
}

