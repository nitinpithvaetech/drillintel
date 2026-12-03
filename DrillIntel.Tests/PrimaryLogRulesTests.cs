using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Dapper;
using DrillIntel.Data;
using DrillIntel.Data.Objects.DataObjects.Models;
using DrillIntel.Data.Objects.DataObjects.Services;
using DrillIntel.Projects;
using DrillIntel.Services;
using DrillIntel.ViewModels;
using DrillIntel.Views;
using Microsoft.Data.Sqlite;
using Xunit;

namespace DrillIntel.Tests;

public class PrimaryLogRulesTests : IDisposable
{
    private readonly string _tempDbPath;
    private readonly ProjectSession _session;
    private readonly WellDataRepository _repo;

    private sealed class DummyProjectService : IProjectService
    {
        public bool CreateNewProject() => false;
        public Task<bool> CreateNewProjectAsync() => Task.FromResult(false);
        public bool OpenProject() => false;
        public bool OpenProject(string filePath) => false;
    }

    private sealed class DummyRecentProjectsService : IRecentProjectsService
    {
        public event EventHandler? RecentProjectsChanged;
        public System.Collections.Generic.IReadOnlyList<DrillIntel.Models.RecentProject> GetRecentProjects() => Array.Empty<DrillIntel.Models.RecentProject>();
        public void AddOrUpdate(string filePath, string? wellName = null, string? fieldName = null) => RecentProjectsChanged?.Invoke(this, EventArgs.Empty);
        public void TogglePin(string filePath) { }
        public void Remove(string filePath) { }
        public void Clear() { }
    }

    public PrimaryLogRulesTests()
    {
        _tempDbPath = Path.Combine(Path.GetTempPath(), $"drillintel_primary_log_{Guid.NewGuid():N}.dintel");
        SchemaInitializer.CreateDatabase(_tempDbPath);
        _session = new ProjectSession();
        _session.Load(_tempDbPath);
        _repo = new WellDataRepository(_session);
    }

    public void Dispose()
    {
        _session.Close();
        _session.Dispose();
        SqliteConnection.ClearAllPools();
        try
        {
            if (File.Exists(_tempDbPath))
                File.Delete(_tempDbPath);
        }
        catch { }
    }

    [Fact]
    public async Task EditTimeLog_SettingSecondLogAsPrimary_ClearsPrimaryOnFirstLog()
    {
        var ds = _session.GetDataService();
        var log1 = new TimeLog { ObjectID = "TL-1", WellID = "W-1", WellboreID = "WB-1", nameLog = "Log1", PrimaryLog = true };
        var log2 = new TimeLog { ObjectID = "TL-2", WellID = "W-1", WellboreID = "WB-1", nameLog = "Log2", PrimaryLog = false };
        string err = "";
        Assert.True(TimeLogService.addTimeLog(ds, log1, ref err), err);
        Assert.True(TimeLogService.addTimeLog(ds, log2, ref err), err);

        var vm = new EditTimeLogViewModel(_session, _repo, "TL-2");
        await vm.InitializeAsync();
        Assert.False(vm.PrimaryLog);

        vm.PrimaryLog = true;
        await vm.SaveAsync();

        var conn = _session.GetConnection();
        int p1 = await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_TIME_LOG WHERE LOG_ID = 'TL-1';");
        int p2 = await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_TIME_LOG WHERE LOG_ID = 'TL-2';");

        Assert.Equal(0, p1);
        Assert.Equal(1, p2);
    }

    [Fact]
    public async Task EditDepthLog_SettingSecondLogAsPrimary_ClearsPrimaryOnFirstLog()
    {
        var ds = _session.GetDataService();
        var log1 = new DepthLog { ObjectID = "DL-1", WellID = "W-1", WellboreID = "WB-1", nameLog = "Depth1", PrimaryLog = true };
        var log2 = new DepthLog { ObjectID = "DL-2", WellID = "W-1", WellboreID = "WB-1", nameLog = "Depth2", PrimaryLog = false };
        string err = "";
        Assert.True(DepthLogService.AddDepthLog(ds, log1, ref err), err);
        Assert.True(DepthLogService.AddDepthLog(ds, log2, ref err), err);

        var vm = new EditDepthLogViewModel(_session, _repo, "DL-2");
        await vm.InitializeAsync();
        Assert.False(vm.PrimaryLog);

        vm.PrimaryLog = true;
        await vm.SaveAsync();

        var conn = _session.GetConnection();
        int p1 = await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_DEPTH_LOG WHERE LOG_ID = 'DL-1';");
        int p2 = await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_DEPTH_LOG WHERE LOG_ID = 'DL-2';");

        Assert.Equal(0, p1);
        Assert.Equal(1, p2);
    }

    [Fact]
    public async Task FirstImportedTimeLog_And_FirstImportedDepthLog_AreMarkedPrimaryAutomatically()
    {
        var ds = _session.GetDataService();
        string err = "";

        var firstTime = new TimeLog { ObjectID = "TL-FIRST", WellID = "W-1", WellboreID = "WB-1", nameLog = "FirstTime", PrimaryLog = false };
        Assert.True(TimeLogService.addTimeLog(ds, firstTime, ref err), err);
        Assert.True(firstTime.PrimaryLog);

        var secondTime = new TimeLog { ObjectID = "TL-SECOND", WellID = "W-1", WellboreID = "WB-1", nameLog = "SecondTime", PrimaryLog = false };
        Assert.True(TimeLogService.addTimeLog(ds, secondTime, ref err), err);
        Assert.False(secondTime.PrimaryLog);

        var firstDepth = new DepthLog { ObjectID = "DL-FIRST", WellID = "W-1", WellboreID = "WB-1", nameLog = "FirstDepth", PrimaryLog = false };
        Assert.True(DepthLogService.AddDepthLog(ds, firstDepth, ref err), err);
        Assert.True(firstDepth.PrimaryLog);

        var secondDepth = new DepthLog { ObjectID = "DL-SECOND", WellID = "W-1", WellboreID = "WB-1", nameLog = "SecondDepth", PrimaryLog = false };
        Assert.True(DepthLogService.AddDepthLog(ds, secondDepth, ref err), err);
        Assert.False(secondDepth.PrimaryLog);

        var conn = _session.GetConnection();
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_TIME_LOG WHERE LOG_ID = 'TL-FIRST';"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_TIME_LOG WHERE LOG_ID = 'TL-SECOND';"));
        Assert.Equal(1, await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_DEPTH_LOG WHERE LOG_ID = 'DL-FIRST';"));
        Assert.Equal(0, await conn.ExecuteScalarAsync<int>("SELECT PRIMARY_LOG FROM VMX_DEPTH_LOG WHERE LOG_ID = 'DL-SECOND';"));
    }

    [Fact]
    public async Task MissingPrimaryLog_PromptsOnProjectOpen_And_BeforeRunningProgram()
    {
        var ds = _session.GetDataService();
        var conn = _session.GetConnection();
        await conn.ExecuteAsync(@"
            INSERT INTO VMX_WELL (WELL_ID, WELL_NAME) VALUES ('W-1', 'Test Well');
            INSERT INTO VMX_TIME_LOG (WELL_ID, WELLBORE_ID, LOG_ID, LOG_NAME, DATA_TABLE_NAME, PRIMARY_LOG)
            VALUES ('W-1', 'WB-1', 'TL-NOPRIMARY', 'TimeNoPrimary', 'timeLog_test', 0);
            INSERT INTO VMX_DEPTH_LOG (WELL_ID, WELLBORE_ID, LOG_ID, LOG_NAME, DATA_TABLE_NAME, PRIMARY_LOG)
            VALUES ('W-1', 'WB-1', 'DL-NOPRIMARY', 'DepthNoPrimary', 'depthLog_test', 0);");

        var initialStatus = await PrimaryLogCheckService.InspectAsync(_session);
        Assert.True(initialStatus.MissingPrimaryTimeLog);
        Assert.True(initialStatus.MissingPrimaryDepthLog);

        // Prompt on project open
        var mainVm = new MainViewModel(_session, new DummyProjectService(), new DummyRecentProjectsService());
        bool openPromptFired = false;
        mainVm.PrimaryLogPromptHandler = (status, isOpen) =>
        {
            if (isOpen)
            {
                openPromptFired = true;
                Assert.True(status.MissingPrimaryTimeLog);
                Assert.True(status.MissingPrimaryDepthLog);
            }
            return PrimaryLogPromptAction.Proceed;
        };

        // Reload project so OnProjectStateChanged triggers project-open prompt
        _session.Load(_tempDbPath);
        await Task.Delay(150);
        Assert.True(openPromptFired);

        // Prompt when running a program (Cancel aborts opening program)
        bool programOpened = false;
        mainVm.OpenProcessTagCreationDialogHandler = _ => { programOpened = true; return false; };
        mainVm.PrimaryLogPromptHandler = (_, isOpen) =>
        {
            Assert.False(isOpen);
            return PrimaryLogPromptAction.Cancel;
        };

        await mainVm.ProcessTagCreationCommand.ExecuteAsync(null);
        Assert.False(programOpened);

        // Prompt -> OpenEditors sets PrimaryLog=true and proceeds to program
        mainVm.PrimaryLogPromptHandler = (_, _) => PrimaryLogPromptAction.OpenEditors;
        mainVm.OpenTimeLogEditorForPrimaryPromptHandler = async log =>
        {
            await conn.ExecuteAsync("UPDATE VMX_TIME_LOG SET PRIMARY_LOG = 1 WHERE LOG_ID = @Id;", new { Id = log.ObjectID });
            return true;
        };
        mainVm.OpenDepthLogEditorForPrimaryPromptHandler = async log =>
        {
            await conn.ExecuteAsync("UPDATE VMX_DEPTH_LOG SET PRIMARY_LOG = 1 WHERE LOG_ID = @Id;", new { Id = log.ObjectID });
            return true;
        };

        await mainVm.ProcessTagCreationCommand.ExecuteAsync(null);
        Assert.True(programOpened);
    }

    [Fact]
    public void ImportDataView_ChannelMappingGrid_DisablesDeletingRows()
    {
        bool? canDelete = null;
        bool? canAdd = null;
        Exception? threadEx = null;

        var thread = new Thread(() =>
        {
            try
            {
                if (System.Windows.Application.Current == null)
                {
                    var app = new System.Windows.Application
                    {
                        ShutdownMode = System.Windows.ShutdownMode.OnExplicitShutdown
                    };
                    app.Resources.MergedDictionaries.Add(new System.Windows.ResourceDictionary
                    {
                        Source = new Uri("pack://application:,,,/MaterialDesignThemes.Wpf;component/Themes/MaterialDesign3.Defaults.xaml", UriKind.Absolute)
                    });
                }

                var view = new ImportDataView();
                canDelete = view.ChannelMappingDataGrid.CanUserDeleteRows;
                canAdd = view.ChannelMappingDataGrid.CanUserAddRows;
                var helpWindow = new ImportDataHelpWindow();
                Assert.NotNull(view.HelpButton);
                Assert.Equal("Data Importer Help", helpWindow.Title);
            }
            catch (Exception ex)
            {
                threadEx = ex;
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();

        Assert.Null(threadEx);
        Assert.False(canDelete);
        Assert.False(canAdd);
    }
}

