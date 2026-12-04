using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using DrillIntel.Data;
using DrillIntel.Data.Objects.DataObjects.Models.Common;
using DrillIntel.Models;
using DrillIntel.Projects;
using DrillIntel.Services;
using DrillIntel.ViewModels;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DrillIntel.Tests;

public class ImportChannelQcTests : IDisposable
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
        public System.Collections.Generic.List<AppChannelMapping> GetChannelMappings() => new();
        public System.Collections.Generic.List<Unit> GetUnits(string? category = null) => new();
        public System.Collections.Generic.List<UnitConverter> GetUnitConversions(string? category = null) => new();
        public double ConvertUnit(double value, string fromUnit, string toUnit) => value;
        public void Close() { }
        public void Dispose() { }
    }

    public ImportChannelQcTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"drillintel_qc_proj_{Guid.NewGuid():N}.dintel");
        _appDbPath = Path.Combine(Path.GetTempPath(), $"drillintel_qc_app_{Guid.NewGuid():N}.sqlite");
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

    private static string BuildTimeLogCsv(int totalRows, int invalidRowsInSppa)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DATETIME,DEPTH,HKLD,RPM,SPPA,BPOS,CIRC,STOR,HDTH");
        var start = new DateTime(2026, 5, 1, 10, 0, 0);
        for (int i = 0; i < totalRows; i++)
        {
            string sppa = i < invalidRowsInSppa ? "" : "2450.5";
            sb.AppendLine($"{start.AddSeconds(i * 5):yyyy-MM-dd HH:mm:ss},{1000 + i * 0.5:F1},180.2,120.0,{sppa},15.4,450.0,12.5,{1000 + i * 0.5:F1}");
        }
        return sb.ToString();
    }

    private static string BuildDepthLogCsv(int totalRows, int invalidRowsInDepth)
    {
        var sb = new StringBuilder();
        sb.AppendLine("DEPTH,GR");
        for (int i = 0; i < totalRows; i++)
        {
            string depth = i < invalidRowsInDepth ? "-999.25" : $"{1000 + i * 0.5:F1}";
            sb.AppendLine($"{depth},55.5");
        }
        return sb.ToString();
    }

    [Fact]
    public async Task TimeLogImport_BlocksWhenRequiredChannelQcIsBelow98Percent_AndAllowsExact98Percent()
    {
        string failCsv = Path.Combine(Path.GetTempPath(), $"tl_qc_fail_{Guid.NewGuid():N}.csv");
        string passCsv = Path.Combine(Path.GetTempPath(), $"tl_qc_pass_{Guid.NewGuid():N}.csv");
        try
        {
            // 979 of 1000 valid = 97.9% (< 98.0%) -> must fail even if close to 98%
            // 98 of 100 valid = 98.0% (>= 98.0%) -> must pass
            File.WriteAllText(failCsv, BuildTimeLogCsv(totalRows: 100, invalidRowsInSppa: 3));
            File.WriteAllText(passCsv, BuildTimeLogCsv(totalRows: 100, invalidRowsInSppa: 2));

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vmFail = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "QcTestWell",
                LogName = "BlockedTimeLog"
            };

            await vmFail.ProcessFileAsync(failCsv);
            await vmFail.SaveAsync();

            Assert.NotNull(vmFail.LastChannelQcValidationResult);
            Assert.False(vmFail.LastChannelQcValidationResult!.IsValid);
            var sppaFail = vmFail.LastChannelQcValidationResult.FailingChannels.FirstOrDefault(c => c.Mnemonic == "SPPA");
            Assert.NotNull(sppaFail);
            Assert.Equal(97.0, sppaFail!.QcPercent, 2);
            Assert.Empty(await _repo.GetTimeLogsAsync());

            var vmPass = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "QcTestWell",
                LogName = "Exact98TimeLog"
            };

            await vmPass.ProcessFileAsync(passCsv);
            await vmPass.SaveAsync();

            Assert.NotNull(vmPass.LastChannelQcValidationResult);
            Assert.True(vmPass.LastChannelQcValidationResult!.IsValid);
            var timeLogs = await _repo.GetTimeLogsAsync();
            Assert.Single(timeLogs);
        }
        finally
        {
            if (File.Exists(failCsv)) File.Delete(failCsv);
            if (File.Exists(passCsv)) File.Delete(passCsv);
        }
    }

    [Fact]
    public async Task TimeLogImport_SucceedsWhenAllRequiredChannelsExceed98Percent()
    {
        string csvPath = Path.Combine(Path.GetTempPath(), $"tl_qc_99_{Guid.NewGuid():N}.csv");
        try
        {
            // 99 of 100 valid for SPPA = 99.0% (> 98%)
            File.WriteAllText(csvPath, BuildTimeLogCsv(totalRows: 100, invalidRowsInSppa: 1));

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "QcTestWell",
                LogName = "ValidTimeLog"
            };

            await vm.ProcessFileAsync(csvPath);
            await vm.SaveAsync();

            Assert.NotNull(vm.LastChannelQcValidationResult);
            Assert.True(vm.LastChannelQcValidationResult!.IsValid);

            var timeLogs = await _repo.GetTimeLogsAsync();
            Assert.Single(timeLogs);
            Assert.Equal("ValidTimeLog", timeLogs[0].nameLog);
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task TimeLogImport_RespectsUserConfiguredQcThresholdInSystemSettings()
    {
        string csvPath = Path.Combine(Path.GetTempPath(), $"tl_qc_95_{Guid.NewGuid():N}.csv");
        try
        {
            // 95% valid in SPPA
            File.WriteAllText(csvPath, BuildTimeLogCsv(totalRows: 100, invalidRowsInSppa: 5));

            // User lowers threshold to 90% in System Settings
            SystemSettings.saveASetting(_appDataService, SystemSettings.ImportMinChannelQcPercent, "90");

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "QcCustomWell",
                LogName = "CustomThresholdLog"
            };

            await vm.ProcessFileAsync(csvPath);
            await vm.SaveAsync();

            Assert.NotNull(vm.LastChannelQcValidationResult);
            Assert.True(vm.LastChannelQcValidationResult!.IsValid);
            Assert.Equal(90.0, vm.LastChannelQcValidationResult.MinRequiredQcPercent);

            var timeLogs = await _repo.GetTimeLogsAsync();
            Assert.Single(timeLogs);
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task TimeLogImport_StrictMode_BlocksWhenAnyOfThe9RequiredChannelsIsMissing()
    {
        string csvPath = Path.Combine(Path.GetTempPath(), $"tl_missing_cols_{Guid.NewGuid():N}.csv");
        try
        {
            // Missing RPM, SPPA, BPOS, CIRC, STOR, HDTH
            File.WriteAllText(csvPath,
                "DATETIME,DEPTH,HKLD\n" +
                "2026-05-01 10:00:00,1000.0,150.0\n" +
                "2026-05-01 10:00:05,1000.5,151.0\n");

            SystemSettings.saveASetting(_appDataService, SystemSettings.ImportRequireAllChannelsMapped, "True");

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);
            var vm = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.TimeLogData,
                OperationType = OperationType.NewData,
                AutoRecalculateRigState = false,
                NewWellName = "StrictWell",
                LogName = "StrictBlockedLog"
            };

            await vm.ProcessFileAsync(csvPath);
            await vm.SaveAsync();

            Assert.NotNull(vm.LastChannelQcValidationResult);
            Assert.False(vm.LastChannelQcValidationResult!.IsValid);
            Assert.Contains(vm.LastChannelQcValidationResult.FailingChannels, c => c.Mnemonic == "SPPA" && !c.IsMapped);
            Assert.Empty(await _repo.GetTimeLogsAsync());
        }
        finally
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
        }
    }

    [Fact]
    public async Task DepthLogImport_CreateAndUpdate_EnforcesDepthQcAtLeast98Percent()
    {
        string badCsv = Path.Combine(Path.GetTempPath(), $"dl_bad_{Guid.NewGuid():N}.csv");
        string goodCsv = Path.Combine(Path.GetTempPath(), $"dl_good_{Guid.NewGuid():N}.csv");
        try
        {
            // 97/100 = 97.0% (must fail < 98%)
            File.WriteAllText(badCsv, BuildDepthLogCsv(totalRows: 100, invalidRowsInDepth: 3));
            // 98/100 = 98.0% (must pass >= 98%)
            File.WriteAllText(goodCsv, BuildDepthLogCsv(totalRows: 100, invalidRowsInDepth: 2));

            var appDbStub = new StubAppDatabaseService(_appDataService, _appDbPath);

            // 1. Blocked on Create New DepthLog when QC == 97.0%
            var vmBad = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.DepthLogData,
                OperationType = OperationType.NewData,
                NewWellName = "DepthQcWell",
                LogName = "BlockedDepthLog"
            };
            await vmBad.ProcessFileAsync(badCsv);
            await vmBad.SaveAsync();

            Assert.NotNull(vmBad.LastChannelQcValidationResult);
            Assert.False(vmBad.LastChannelQcValidationResult!.IsValid);
            Assert.Empty(await _repo.GetDepthLogsAsync());

            // 2. Allowed on Create New DepthLog when QC == 98.0%
            var vmGood = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.DepthLogData,
                OperationType = OperationType.NewData,
                NewWellName = "DepthQcWell",
                LogName = "ValidDepthLog"
            };
            await vmGood.ProcessFileAsync(goodCsv);
            await vmGood.SaveAsync();

            var depthLogs = await _repo.GetDepthLogsAsync();
            Assert.Single(depthLogs);

            // 3. Blocked on Update Existing DepthLog when QC == 97.0%
            var vmUpdateBad = new ImportDataViewModel(_session, appDbStub)
            {
                SuppressMessageBoxes = true,
                TypeOfDataInput = ImportDataType.DepthLogData,
                OperationType = OperationType.UpdateData,
                SelectedExistingDepthLog = depthLogs[0]
            };
            await vmUpdateBad.ProcessFileAsync(badCsv);
            await vmUpdateBad.SaveAsync();

            Assert.NotNull(vmUpdateBad.LastChannelQcValidationResult);
            Assert.False(vmUpdateBad.LastChannelQcValidationResult!.IsValid);
        }
        finally
        {
            if (File.Exists(badCsv)) File.Delete(badCsv);
            if (File.Exists(goodCsv)) File.Delete(goodCsv);
        }
    }
}

