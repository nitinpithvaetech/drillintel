using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Dapper;
using DrillIntel.Data;
using DrillIntel.Data.Objects.DataObjects.Models;
using SystemSettings = DrillIntel.Data.Objects.DataObjects.Models.Common.SystemSettings;
using DrillIntel.Models;
using DrillIntel.Projects;
using DrillIntel.Services;
using DrillIntel.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DrillIntel.Tests;

public class ImportQcEndToEndTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly string _appDbPath;
    private readonly ProjectSession _session;
    private readonly WellDataRepository _repo;
    private readonly DataServiceDIntel _appDataService;

    private sealed class StubAppDatabaseService : IAppDatabaseService
    {
        private readonly IDataServiceDIntel _ds;
        public StubAppDatabaseService(IDataServiceDIntel ds, string path)
        {
            _ds = ds;
            DatabasePath = path;
            TemplatePath = path;
        }
        public string DatabasePath { get; }
        public string TemplatePath { get; }
        public bool IsInitialized => true;
        public void Initialize() { }
        public IDataServiceDIntel GetDataService() => _ds;
        public List<AppChannelMapping> GetChannelMappings() => new();
        public List<DrillIntel.Models.Unit> GetUnits(string? category = null) => new();
        public List<DrillIntel.Models.UnitConverter> GetUnitConversions(string? category = null) => new();
        public double ConvertUnit(double value, string fromUnit, string toUnit) => value;
        public void Close() { }
        public void Dispose() { }
    }

    public ImportQcEndToEndTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"drillintel_qc2_proj_{Guid.NewGuid():N}.dintel");
        _appDbPath = Path.Combine(Path.GetTempPath(), $"drillintel_qc2_app_{Guid.NewGuid():N}.sqlite");
        SchemaInitializer.CreateDatabase(_tempDbPath);
        _session = new ProjectSession();
        _session.Load(_tempDbPath);
        _repo = new WellDataRepository(_session);

        _appDataService = new DataServiceDIntel(_appDbPath);
        SystemSettings.EnsureTableExists(_appDataService);
        SystemSettings.EnsureDefaultSettings(_appDataService);
    }

    public void Dispose()
    {
        _session.Close();
        _session.Dispose();
        try { _appDataService.CloseConnection(); } catch { }
        try { _appDataService.Dispose(); } catch { }
        SqliteConnection.ClearAllPools();
        try { if (File.Exists(_tempDbPath)) File.Delete(_tempDbPath); } catch { }
        try { if (File.Exists(_appDbPath)) File.Delete(_appDbPath); } catch { }
    }

    [Fact]
    public void Policy_ResolvesAliasesSuffixesSentinelsNegatives_AndClassificationWithoutSampling()
    {
        // Channel variation / alias resolution
        Assert.Equal("DEPTH", ChannelValidationPolicy.ResolveChannelKey("DEPT"));
        Assert.Equal("DEPTH", ChannelValidationPolicy.ResolveChannelKey("Measured Depth"));
        Assert.Equal("HKLD", ChannelValidationPolicy.ResolveChannelKey("HKLD_1"));
        Assert.Equal("RPM", ChannelValidationPolicy.ResolveChannelKey("RPM#2"));
        Assert.Equal("STOR", ChannelValidationPolicy.ResolveChannelKey("Surface Torque"));
        Assert.Equal("HDTH", ChannelValidationPolicy.ResolveChannelKey("HDTH_01"));
        Assert.Equal("BPOS", ChannelValidationPolicy.ResolveChannelKey("BPOS_1"));
        Assert.Equal("CIRC", ChannelValidationPolicy.ResolveChannelKey("Circulation"));
        Assert.Equal("DATETIME", ChannelValidationPolicy.ResolveChannelKey("DATE_TIME"));

        // Mandatory null/sentinel exemption must always hold
        Assert.False(ChannelValidationPolicy.AllowsNullOrSentinel("DEPTH"));
        Assert.False(ChannelValidationPolicy.AllowsNullOrSentinel("DATETIME"));
        Assert.True(ChannelValidationPolicy.AllowsNullOrSentinel("RPM"));
        Assert.True(ChannelValidationPolicy.AllowsNullOrSentinel("HKLD"));

        // Negative restriction table + BPOS/CIRC permissive default
        foreach (var restricted in new[] { "DEPTH", "HKLD", "RPM", "SPPA", "PRESS", "PUMP", "TORQ", "TQA", "WOB", "GAMMA", "GR", "STOR", "HDTH", "RPM#1", "HKLD_2" })
        {
            Assert.False(ChannelValidationPolicy.AllowsNegative(restricted));
        }
        Assert.True(ChannelValidationPolicy.AllowsNegative("BPOS"));
        Assert.True(ChannelValidationPolicy.AllowsNegative("CIRC"));
        Assert.True(ChannelValidationPolicy.AllowsNegative("UNKNOWN_CUSTOM"));

        // Check order: null -> sentinels (BEFORE negative!) -> Float InvariantCulture -> IsFinite -> negative rule
        var customNulls = new[] { "-999.9", "NULL_VAL" };
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("-999.25", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("-9999", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("-999", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("-999.9", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("NULL_VAL", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Missing, ChannelValidationPolicy.TryValidateNumeric("   ", "DEPTH", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidFormatOrNonFinite, ChannelValidationPolicy.TryValidateNumeric("NaN", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidFormatOrNonFinite, ChannelValidationPolicy.TryValidateNumeric("Infinity", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidFormatOrNonFinite, ChannelValidationPolicy.TryValidateNumeric("ABC", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidNegative, ChannelValidationPolicy.TryValidateNumeric("-5.0", "RPM", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidNegative, ChannelValidationPolicy.TryValidateNumeric("-1.0", "STOR", customNulls).Status);
        Assert.Equal(NumericValidationStatus.InvalidNegative, ChannelValidationPolicy.TryValidateNumeric("-2.0", "HDTH", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Valid, ChannelValidationPolicy.TryValidateNumeric("-1.5", "BPOS", customNulls).Status);
        Assert.Equal(NumericValidationStatus.Valid, ChannelValidationPolicy.TryValidateNumeric("-1.5", "CIRC", customNulls).Status);

        // Metadata-only classification: known numeric stays numeric even when values might be text;
        // LAS curve units classify custom numeric curves; unknown without metadata fails open to Text.
        Assert.Equal(ChannelDataType.Numeric, ChannelValidationPolicy.ClassifyColumn("RPM", "RPM"));
        Assert.Equal(ChannelDataType.Numeric, ChannelValidationPolicy.ClassifyColumn("RPM", null, explicitMappingDataType: "String"));
        Assert.Equal(ChannelDataType.Text, ChannelValidationPolicy.ClassifyColumn("REMARKS", "Dynamic (New Column)"));
        Assert.Equal(ChannelDataType.Text, ChannelValidationPolicy.ClassifyColumn("STATUS", null));

        var lasMeta = new DepthLogMetadata { NullValue = "-999.25" };
        lasMeta.CurveUnits["MYCURVE"] = "GAPI";
        Assert.Equal(ChannelDataType.Numeric, ChannelValidationPolicy.ClassifyColumn("MYCURVE", null, fileMetadata: lasMeta));
    }

    [Fact]
    public async Task Stage1_UnroundedComparison_Boundary9796RoundsTo980Display_StillFails()
    {
        // 2449 / 2500 = 97.96% (displays as 98.0%, but unrounded is < 98.0% so Stage 1 must FAIL)
        string csvPath = Path.Combine(Path.GetTempPath(), $"tl_9796_{Guid.NewGuid():N}.csv");
        try
        {
            var sb = new StringBuilder();
            sb.AppendLine("DATETIME,DEPTH,RPM");
            var start = new DateTime(2026, 5, 1, 0, 0, 0);
            for (int i = 0; i < 2500; i++)
            {
                string rpm = i < 51 ? "" : "120.0";
                sb.AppendLine($"{start.AddSeconds(i):yyyy-MM-dd HH:mm:ss},{1000 + i * 0.1:F1},{rpm}");
            }
            File.WriteAllText(csvPath, sb.ToString());

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "UnroundedWell",
                LogName = "UnroundedFailLog"
            };

            await vm.ProcessFileAsync(csvPath);
            await vm.SaveAsync();

            Assert.NotNull(vm.LastChannelQcValidationResult);
            Assert.False(vm.LastChannelQcValidationResult!.IsValid);
            var rpmFail = vm.LastChannelQcValidationResult.FailingChannels.First(c => c.Mnemonic == "RPM");
            Assert.InRange(rpmFail.QcPercent, 97.95, 97.97);
            Assert.Empty(await _repo.GetTimeLogsAsync());
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task Stage1_ZeroDataRows_And_100Percent_And_ZeroDisabled_BehaveCorrectly()
    {
        string emptyCsv = Path.Combine(Path.GetTempPath(), $"empty_{Guid.NewGuid():N}.csv");
        string nearPerfectCsv = Path.Combine(Path.GetTempPath(), $"near100_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(emptyCsv, "DATETIME,DEPTH,HKLD,RPM,SPPA,BPOS,CIRC,STOR,HDTH\n");
            File.WriteAllText(nearPerfectCsv,
                "DATETIME,DEPTH,RPM\n" +
                "2026-05-01 10:00:00,1000.0,120.0\n" +
                "2026-05-01 10:00:05,1000.5,\n");

            var requiredTime = ImportDataViewModel.GetDefaultMappingChannels(ImportDataType.TimeLogData);
            var mappings = new List<ColumnMappingRow>
            {
                new() { VuMaxColumnID = "DATETIME", SourceColumnName = "DATETIME" },
                new() { VuMaxColumnID = "DEPTH", SourceColumnName = "DEPTH" },
                new() { VuMaxColumnID = "RPM", SourceColumnName = "RPM" }
            };

            // Zero rows must fail Stage 1 with a clear message before creating DB tables
            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vmEmpty = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "EmptyWell",
                LogName = "EmptyLog"
            };
            await vmEmpty.ProcessFileAsync(emptyCsv);
            await vmEmpty.SaveAsync();

            Assert.NotNull(vmEmpty.LastChannelQcValidationResult);
            Assert.False(vmEmpty.LastChannelQcValidationResult!.IsValid);
            Assert.Contains("no data rows", vmEmpty.LastChannelQcValidationResult.ErrorMessage!, StringComparison.OrdinalIgnoreCase);
            Assert.Empty(await _repo.GetTimeLogsAsync());

            // 100% threshold requires all rows valid (50% must fail)
            var res100 = ImportChannelQcValidator.Validate(
                nearPerfectCsv, ImportDataType.TimeLogData, requiredTime, mappings, 1, 2,
                dateTimeOptions: new TimeLogDateTimeOptions(), minRequiredQcPercent: 100.0, requireAllChannelsMapped: false);
            Assert.False(res100.IsValid);

            // 0% disables Stage 1 check
            var resDisabled = ImportChannelQcValidator.Validate(
                nearPerfectCsv, ImportDataType.TimeLogData, requiredTime, mappings, 1, 2,
                dateTimeOptions: new TimeLogDateTimeOptions(), minRequiredQcPercent: 0.0, requireAllChannelsMapped: false);
            Assert.True(resDisabled.IsValid);
        }
        finally
        {
            if (File.Exists(emptyCsv)) File.Delete(emptyCsv);
            if (File.Exists(nearPerfectCsv)) File.Delete(nearPerfectCsv);
        }
    }

    [Fact]
    public async Task Stage2_TextColumnsDoNotInvalidateRows_WhileKnownNumericWithTextDoes_FullImport()
    {
        // Regression test for main bug: TimeLog with REMARKS / STATUS text columns must score 100%,
        // while RPM containing "ABC" must remain numeric and flag only that row invalid.
        string csvValidText = Path.Combine(Path.GetTempPath(), $"tl_text_ok_{Guid.NewGuid():N}.csv");
        string csvRpmBad = Path.Combine(Path.GetTempPath(), $"tl_rpm_abc_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(csvValidText,
                "DATETIME,DEPTH,HKLD,RPM,SPPA,BPOS,CIRC,STOR,HDTH,REMARKS,STATUS,COMMENTS\n" +
                "2026-05-01 10:00:00,1000.0,150.0,120.0,2200.0,-0.5,-1.0,12.0,1000.0,Drilling ahead,OK,Smooth torque\n" +
                "2026-05-01 10:00:05,1000.5,151.0,-999.25,2210.0,14.5,450.0,12.5,1000.5,Making connection,RIGGING,Optional RPM null allowed in Stage 2\n");

            // Disable Stage 1 so we test Stage 2 cleanly on CSV with ABC in row 2 and blank/non-numeric in row 3
            SystemSettings.saveASetting(_appDataService, SystemSettings.ImportMinChannelQcPercent, "0");

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "TextTestWell",
                LogName = "TextValidLog"
            };

            await vm.ProcessFileAsync(csvValidText);
            await vm.SaveAsync();

            var timeLogs = await _repo.GetTimeLogsAsync();
            Assert.Single(timeLogs);
            Assert.Equal(100.0, timeLogs[0].QcScore);
            Assert.StartsWith("QC: 100.0%", timeLogs[0].description);

            // Verify REMARKS / STATUS text survived intact in SQLite
            var ds = _session.GetDataService();
            var dt = ds.GetTable($"SELECT REMARKS, STATUS, COMMENTS FROM [{timeLogs[0].__dataTableName}] ORDER BY DATA_INDEX ASC;");
            Assert.Equal(2, dt.Rows.Count);
            Assert.Equal("Drilling ahead", dt.Rows[0]["REMARKS"]?.ToString());
            Assert.Equal("RIGGING", dt.Rows[1]["STATUS"]?.ToString());

            // Now test known numeric RPM containing "ABC" on row 2 out of 3 (with valid text column) -> 2/3 = 66.7%
            File.WriteAllText(csvRpmBad,
                "DATETIME,DEPTH,HKLD,RPM,REMARKS\n" +
                "2026-05-01 10:00:00,1000.0,150.0,120.0,Good row 1\n" +
                "2026-05-01 10:00:05,1000.5,151.0,ABC,Bad numeric text in RPM\n" +
                "2026-05-01 10:00:10,1001.0,152.0,125.0,Good row 3\n");

            var vm2 = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "TextTestWell",
                LogName = "RpmTextInvalidLog"
            };
            await vm2.ProcessFileAsync(csvRpmBad);
            await vm2.SaveAsync();

            timeLogs = await _repo.GetTimeLogsAsync();
            var badLog = timeLogs.First(l => l.nameLog == "RpmTextInvalidLog");
            // Single QC calculation & rounding consistency across description, VMX_TIME_LOG.QC_SCORE, and VMX_TIME_LOG_SUMMARY.QcScore
            Assert.Equal(66.7, badLog.QcScore);
            Assert.StartsWith("QC: 66.7%", badLog.description);

            var vmxRow = ds.GetTable($"SELECT QC_SCORE, DESCRIPTION FROM VMX_TIME_LOG WHERE LOG_ID = '{badLog.ObjectID}';");
            var sumRow = ds.GetTable($"SELECT QcScore FROM VMX_TIME_LOG_SUMMARY WHERE LogId = '{badLog.ObjectID}' ORDER BY Id DESC LIMIT 1;");
            Assert.Equal(66.7, Convert.ToDouble(vmxRow.Rows[0]["QC_SCORE"]), 1);
            Assert.StartsWith("QC: 66.7%", vmxRow.Rows[0]["DESCRIPTION"]?.ToString());
            Assert.Equal(66.7, Convert.ToDouble(sumRow.Rows[0]["QcScore"]), 1);
        }
        finally
        {
            if (File.Exists(csvValidText)) File.Delete(csvValidText);
            if (File.Exists(csvRpmBad)) File.Delete(csvRpmBad);
        }
    }

    [Fact]
    public async Task Stage2_SharedEvaluator_ProducesSameResultAcrossCreateDepthUpdateAndTimeUpdate()
    {
        var conn = _session.GetConnection();
        string createTimeTbl = "timeLog_shared_create";
        string updateTimeTbl = "timeLog_shared_update";
        string updateDepthTbl = "depthLog_shared_update";

        await conn.ExecuteAsync($@"
            CREATE TABLE [{createTimeTbl}] (DATA_INDEX DECIMAL(8), [DATETIME] DATETIME NOT NULL, [DEPTH] DECIMAL(16,5), [HKLD] DECIMAL(16,5), [RPM] DECIMAL(16,5), [STOR] DECIMAL(16,5), [REMARKS] TEXT);
            CREATE TABLE [{updateTimeTbl}] (DATA_INDEX DECIMAL(8), [DATETIME] DATETIME NOT NULL, [DEPTH] DECIMAL(16,5), [HKLD] DECIMAL(16,5), [RPM] DECIMAL(16,5), [STOR] DECIMAL(16,5), [REMARKS] TEXT);
            CREATE UNIQUE INDEX [{updateTimeTbl}_PK] ON [{updateTimeTbl}]([DATETIME]);
            CREATE TABLE [{updateDepthTbl}] (DATA_INDEX DECIMAL(8), [DEPTH] DECIMAL(16,5) NOT NULL, [HKLD] DECIMAL(16,5), [RPM] DECIMAL(16,5), [STOR] DECIMAL(16,5), [REMARKS] TEXT);
            CREATE UNIQUE INDEX [{updateDepthTbl}_PK] ON [{updateDepthTbl}]([DEPTH]);");

        // Same channel data:
        // Row 1: completely valid with REMARKS text
        // Row 2: optional RPM is -999.25 sentinel -> VALID in Stage 2!
        // Row 3: STOR is -5.0 -> INVALID negative in Stage 2!
        // Row 4: RPM is "ABC" -> INVALID non-numeric in known numeric channel!
        // Row 5: mandatory DEPTH is -999.25 sentinel -> INVALID mandatory!
        // Result expected across ALL THREE methods: 2 / 5 = 40.0%
        string csvPath = Path.Combine(Path.GetTempPath(), $"shared_eval_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(csvPath,
                "DATETIME,DEPTH,HKLD,RPM,STOR,REMARKS\n" +
                "2026-05-01 10:00:00,1000.0,150.0,120.0,10.0,Valid row 1\n" +
                "2026-05-01 10:00:05,1001.0,151.0,-999.25,11.0,Optional sentinel allowed\n" +
                "2026-05-01 10:00:10,1002.0,152.0,122.0,-5.0,Negative STOR invalid\n" +
                "2026-05-01 10:00:15,1003.0,153.0,ABC,13.0,Text in RPM invalid\n" +
                "2026-05-01 10:00:20,-999.25,154.0,124.0,14.0,Missing DEPTH invalid\n");

            var timeMappings = new List<ChannelMapping>
            {
                new() { CsvColumnHeader = "DATETIME", MappedVumaxChannel = "DATETIME" },
                new() { CsvColumnHeader = "DEPTH", MappedVumaxChannel = "DEPTH" },
                new() { CsvColumnHeader = "HKLD", MappedVumaxChannel = "HKLD" },
                new() { CsvColumnHeader = "RPM", MappedVumaxChannel = "RPM" },
                new() { CsvColumnHeader = "STOR", MappedVumaxChannel = "STOR" },
                new() { CsvColumnHeader = "REMARKS", MappedVumaxChannel = "REMARKS" }
            };

            var depthMappings = timeMappings.Where(m => m.MappedVumaxChannel != "DATETIME").ToList();
            var dtOptions = new TimeLogDateTimeOptions { DateFormat = DateFormatType.ISOFormat };

            var createRes = await _repo.StreamImportDataAsync(createTimeTbl, csvPath, timeMappings, 1, 2, ",", null, null, default, dtOptions);
            var updateTimeRes = await _repo.StreamUpdateTimeDataAsync(updateTimeTbl, csvPath, timeMappings, 1, 2, ",", null, dtOptions, UpdateMethodType.DateTimeComaparision);
            var updateDepthRes = await _repo.StreamUpdateDepthDataAsync(updateDepthTbl, csvPath, depthMappings, 1, 2, ",");

            Assert.Equal(5, createRes.TotalRows);
            Assert.Equal(2, createRes.ValidRows);
            Assert.Equal(40.0, createRes.QcScore);

            Assert.Equal(createRes.TotalRows, updateTimeRes.TotalRows);
            Assert.Equal(createRes.ValidRows, updateTimeRes.ValidRows);
            Assert.Equal(createRes.QcScore, updateTimeRes.QcScore);

            Assert.Equal(createRes.TotalRows, updateDepthRes.TotalRows);
            Assert.Equal(createRes.ValidRows, updateDepthRes.ValidRows);
            Assert.Equal(createRes.QcScore, updateDepthRes.QcScore);
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task Stage2_OutOfOrderSequence_DoesNotInvalidateValidRows_And_ZeroRowsYieldNullQc()
    {
        var conn = _session.GetConnection();
        string seqTable = "timeLog_outoforder";
        string zeroTable = "depthLog_zerorows";
        await conn.ExecuteAsync($@"
            CREATE TABLE [{seqTable}] (DATA_INDEX DECIMAL(8), [DATETIME] DATETIME NOT NULL, [DEPTH] DECIMAL(16,5));
            CREATE TABLE [{zeroTable}] (DATA_INDEX DECIMAL(8), [DEPTH] DECIMAL(16,5) NOT NULL);");

        string seqCsv = Path.Combine(Path.GetTempPath(), $"seq_{Guid.NewGuid():N}.csv");
        string emptyCsv = Path.Combine(Path.GetTempPath(), $"z_{Guid.NewGuid():N}.csv");
        try
        {
            // Out-of-order timestamp + depth reversal: consistency warning only, not Stage 2 invalid
            File.WriteAllText(seqCsv,
                "DATETIME,DEPTH\n" +
                "2026-05-01 10:00:10,1010.0\n" +
                "2026-05-01 10:00:05,1005.0\n");

            File.WriteAllText(emptyCsv, "DEPTH\n");

            var seqRes = await _repo.StreamImportDataAsync(
                seqTable,
                seqCsv,
                new List<ChannelMapping>
                {
                    new() { CsvColumnHeader = "DATETIME", MappedVumaxChannel = "DATETIME" },
                    new() { CsvColumnHeader = "DEPTH", MappedVumaxChannel = "DEPTH" }
                },
                1, 2, ",", null, null, default, new TimeLogDateTimeOptions());

            Assert.Equal(2, seqRes.TotalRows);
            Assert.False(seqRes.IsSequential);
            Assert.Equal(100.0, seqRes.QcScore);

            var zeroRes = await _repo.StreamImportDataAsync(
                zeroTable,
                emptyCsv,
                new List<ChannelMapping> { new() { CsvColumnHeader = "DEPTH", MappedVumaxChannel = "DEPTH" } },
                1, 2);

            Assert.Equal(0, zeroRes.TotalRows);
            Assert.Null(zeroRes.NullableQcScore);
            Assert.Equal(0.0, zeroRes.QcScore); // Never 100.0 on zero rows!
        }
        finally
        {
            if (File.Exists(seqCsv)) File.Delete(seqCsv);
            if (File.Exists(emptyCsv)) File.Delete(emptyCsv);
        }
    }

    [Fact]
    public async Task Dashboard_PrefersPersistedQcScore_ExcludesMissingScores_AndHandlesZeroScoredLogs()
    {
        await _repo.EnsureWellAsync("DashWell");

        // 1. Log with persisted QC_SCORE = 80.0 (even if DESCRIPTION says QC: 50.0% -> persisted column wins)
        var logWithPersisted = new TimeLog
        {
            ObjectID = "tl-persisted",
            nameLog = "LogSharedName",
            nameWell = "DashWell",
            __WellName = "DashWell",
            __dataTableName = "timeLog_p1",
            comments = "Success",
            QcScore = 80.0,
            description = "QC: 50.0% • 01-05-2026 10:00 AM",
            creationDate = DateTime.Now.ToString("dd-MMM-yyyy HH:mm:ss")
        };
        await _repo.LogTimeLogAsync(logWithPersisted);

        // 2. Legacy log with NULL QC_SCORE in DB but DESCRIPTION = "QC: 90.0% • ..." -> fallback parses 90.0
        var legacyLog = new DepthLog
        {
            ObjectID = "dl-legacy",
            nameLog = "LegacyDepth",
            nameWell = "DashWell",
            __WellName = "DashWell",
            __dataTableName = "depthLog_l1",
            comments = "Success",
            description = "QC: 90.0% • 01-05-2026 10:05 AM",
            creationDate = DateTime.Now.ToString("dd-MMM-yyyy HH:mm:ss")
        };
        await _repo.LogDepthLogAsync(legacyLog);
        var conn = _session.GetConnection();
        await conn.ExecuteAsync("UPDATE VMX_DEPTH_LOG SET QC_SCORE = NULL WHERE LOG_ID = 'dl-legacy';");
        await conn.ExecuteAsync("UPDATE VMX_DEPTH_LOG_SUMMARY SET QcScore = NULL WHERE LogId = 'dl-legacy';");

        // 3. Unscored / zero-row log with same name as Log 1 (NULL QC_SCORE & no QC in description) -> excluded from average, not treated as 100% or 0%
        var unscoredLog = new TimeLog
        {
            ObjectID = "tl-unscored",
            nameLog = "LogSharedName",
            nameWell = "DashWell",
            __WellName = "DashWell",
            __dataTableName = "timeLog_u1",
            comments = "Success",
            QcScore = null,
            description = "QC: N/A • 01-05-2026 10:10 AM",
            creationDate = DateTime.Now.ToString("dd-MMM-yyyy HH:mm:ss")
        };
        await _repo.LogTimeLogAsync(unscoredLog);

        var dash = new DashboardViewModel(_session, _repo);
        await dash.LoadDataAsync();

        // Average of (80.0, 90.0) = 85.0% (unscored excluded, NOT (80+90+100)/3 = 90.0% and NOT (80+90+0)/3 = 56.7%)
        Assert.StartsWith("85.0% - Good", dash.QcStatus);
        Assert.Contains(dash.ActivityLog, a => a.Contains("(QC: N/A)"));

        // Verify when ONLY unscored logs exist -> N/A, no divide-by-zero, never fabricated 100%
        await conn.ExecuteAsync("DELETE FROM VMX_TIME_LOG WHERE LOG_ID = 'tl-persisted';");
        await conn.ExecuteAsync("DELETE FROM VMX_TIME_LOG_SUMMARY WHERE LogId = 'tl-persisted';");
        await conn.ExecuteAsync("DELETE FROM VMX_DEPTH_LOG WHERE LOG_ID = 'dl-legacy';");
        await conn.ExecuteAsync("DELETE FROM VMX_DEPTH_LOG_SUMMARY WHERE LogId = 'dl-legacy';");

        await dash.LoadDataAsync();
        Assert.Equal("N/A", dash.QcStatus);
    }

    [Fact]
    public async Task WellSMainTimelogShort_ImportsAt99Percent_WithSentinelsInOptionalChannelsAndGammaDepth()
    {
        // Real VuMaxDr export behavior (D:\WellS-Main-TimelogData-short.csv):
        // - DATETIME, DEPTH, BPOS, CIRC, HDTH are 100% valid
        // - HKLD, RPM, SPPA, STOR are -999.25000 (valid VuMaxDr idle-sensor sentinels -> allowed in Stage 1 & Stage 2)
        // - GAMMA_DEPTH is -50.0 (offset depth, must NOT trigger negative GAMMA rule)
        // - NEXT_DATETIME, REMARKS, BLANK fields are accepted as text without penalizing QC
        string fallbackCsv = Path.Combine(Path.GetTempPath(), $"wells_short_{Guid.NewGuid():N}.csv");
        try
        {
            File.WriteAllText(fallbackCsv,
                "ACTIVITY,BPOS,CIRC,DATETIME,DEPTH,DIFP,GAMMA_DEPTH,GAMMA_RAY,HDTH,HKLD,NEXT_DATETIME,SPPA,REMARKS,RIG_STATE_COLOR,RPM,STOR\n" +
                "10.0,119.3,0.0,28-Mar-2014 02:35:30,0.0,-1.1,-50.0,-999.25,0.0,-999.25,3/27/2014 9:05:40 PM,-999.25,,-8355712.0,-999.25,-999.25\n" +
                "10.0,119.3,0.0,28-Mar-2014 02:35:40,0.0,-1.1,-50.0,-999.25,0.0,-999.25,3/27/2014 9:05:50 PM,-999.25,Note text,-8355712.0,-999.25,-999.25\n");

            string targetCsv = File.Exists(@"D:\WellS-Main-TimelogData-short.csv")
                ? @"D:\WellS-Main-TimelogData-short.csv"
                : fallbackCsv;

            // With App Settings (99% & RequireAllChannelsMapped = True), import must SUCCEED
            SystemSettings.saveASetting(_appDataService, SystemSettings.ImportMinChannelQcPercent, "99");
            SystemSettings.saveASetting(_appDataService, SystemSettings.ImportRequireAllChannelsMapped, "True");

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "WellSTest",
                LogName = "WellSShortImported"
            };
            await vm.ProcessFileAsync(targetCsv);
            await vm.SaveAsync();

            Assert.NotNull(vm.LastChannelQcValidationResult);
            Assert.True(vm.LastChannelQcValidationResult!.IsValid);

            var timeLogs = await _repo.GetTimeLogsAsync();
            Assert.Single(timeLogs);
            Assert.Equal(100.0, timeLogs[0].QcScore);
            Assert.StartsWith("QC: 100.0%", timeLogs[0].description);
        }
        finally
        {
            if (File.Exists(fallbackCsv)) File.Delete(fallbackCsv);
        }
    }
}
