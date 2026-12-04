using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DrillIntel.Data;
using DrillIntel.Models;
using DrillIntel.Projects;
using DrillIntel.Services;
using DrillIntel.Data.Objects.DataObjects.Models;

namespace DrillIntel.ViewModels;

public partial class DashboardViewModel : ObservableObject
{
    private readonly ProjectSession? _session;
    private readonly IWellDataRepository? _repository;
    private readonly System.Threading.SemaphoreSlim _loadDataLock = new(1, 1);

    [ObservableProperty]
    private string _qcStatus = "N/A";

    [ObservableProperty]
    private string _qcColor = "#4CAF50";

    [ObservableProperty]
    private string _recentImports = "No imports yet";

    [ObservableProperty]
    private Well? _selectedWell;

    [ObservableProperty]
    private WellTreeNode? _selectedNode;

    partial void OnSelectedNodeChanged(WellTreeNode? oldValue, WellTreeNode? newValue)
    {
        if (oldValue != null)
        {
            oldValue.PropertyChanged -= OnSelectedNodeItemPropertyChanged;
        }
        if (newValue != null)
        {
            newValue.PropertyChanged += OnSelectedNodeItemPropertyChanged;
        }

        SyncDataToParentTimelogCommand.NotifyCanExecuteChanged();
    }

    private void OnSelectedNodeItemPropertyChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(WellTreeNode.IsLinkedTimeLog) ||
            e.PropertyName == nameof(WellTreeNode.Tag))
        {
            SyncDataToParentTimelogCommand.NotifyCanExecuteChanged();
            OnPropertyChanged(nameof(SelectedNode));
        }
    }

    [ObservableProperty]
    private bool _hasData;

    [ObservableProperty]
    private bool _isLoading;

    public ObservableCollection<Well> AvailableWells { get; } = new();

    public ObservableCollection<WellTreeNode> WellTree { get; } = new();

    public ObservableCollection<string> ActivityLog { get; } = new();

    private readonly System.Windows.Threading.DispatcherTimer? _adScrollTimer;

    public ObservableCollection<MarketingAdSlide> AdSlides { get; } = new();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideCountDisplay))]
    private MarketingAdSlide? _currentAdSlide;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SlideCountDisplay))]
    private int _currentSlideIndex;

    [ObservableProperty]
    private bool _isAutoScrollPaused;

    public string SlideCountDisplay => AdSlides.Count > 0 ? $"{CurrentSlideIndex + 1} / {AdSlides.Count}" : "1 / 1";

    public DashboardViewModel() : this(null, null)
    {
    }

    public DashboardViewModel(ProjectSession? session) : this(session, null)
    {
    }

    public DashboardViewModel(ProjectSession? session, IWellDataRepository? repository)
    {
        _session = session;
        _repository = repository ?? (_session != null ? new WellDataRepository(_session) : null);

        if (_session != null)
        {
            _session.DataChanged += OnDataChanged;
        }

        InitializeAdSlides();

        if (System.Windows.Application.Current != null)
        {
            try
            {
                _adScrollTimer = new System.Windows.Threading.DispatcherTimer
                {
                    Interval = TimeSpan.FromSeconds(3.5)
                };
                _adScrollTimer.Tick += (s, e) =>
                {
                    if (!IsAutoScrollPaused)
                    {
                        NextAdSlide();
                    }
                };
                _adScrollTimer.Start();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Error initializing ad scroll timer: {ex}");
            }
        }

        _ = LoadDataAsync();
    }

    private void InitializeAdSlides()
    {
        AdSlides.Clear();

        var slides = new List<MarketingAdSlide>
        {
            new MarketingAdSlide
            {
                Index = 0,
                Title = "Real-Time KPI Analytics",
                Badge = "Drilling Optimization",
                Description = "Live drilling analytics, ROP optimization, and automated rig performance benchmarks.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide1_kpi_dashboard.png",
                CategoryColor = "#0284C7",
                AccentIcon = "ChartLineVariant",
                IsActive = true
            },
            new MarketingAdSlide
            {
                Index = 1,
                Title = "Engineering-Grade Analytics",
                Badge = "High Precision",
                Description = "Torque, drag, hydraulics modeling, and broomstick hookload curve family analysis.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide2_engineering_analytics.png",
                CategoryColor = "#4F46E5",
                AccentIcon = "EngineOutline"
            },
            new MarketingAdSlide
            {
                Index = 2,
                Title = "NPT & Rig State Monitoring",
                Badge = "Operation Tracking",
                Description = "Automated slip-to-slip cycle classification, invisible lost time, and crew efficiency.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide3_rig_state_monitoring.png",
                CategoryColor = "#059669",
                AccentIcon = "ChartTimelineVariant"
            },
            new MarketingAdSlide
            {
                Index = 3,
                Title = "VuMax AI Smart Alerts",
                Badge = "Predictive AI",
                Description = "Real-time drilling anomaly detection and instant notifications direct to field tablets.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide4_ai_anomaly_tablet.png",
                CategoryColor = "#D97706",
                AccentIcon = "TabletDashboard"
            },
            new MarketingAdSlide
            {
                Index = 4,
                Title = "Mobile Operations Hub",
                Badge = "24/7 Mobility",
                Description = "Executive mobile dashboard bringing live rig telemetry to drillers & superintendents.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide5_mobile_drilling_app.png",
                CategoryColor = "#7C3AED",
                AccentIcon = "CellphoneLink"
            },
            new MarketingAdSlide
            {
                Index = 5,
                Title = "Stuck Pipe Early Warning",
                Badge = "Hazard Prevention",
                Description = "Early detection of pack-off and stuck pipe events to safeguard downhole assemblies.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide6_stuck_pipe_prevention.png",
                CategoryColor = "#DC2626",
                AccentIcon = "AlertDecagramOutline"
            },
            new MarketingAdSlide
            {
                Index = 6,
                Title = "Sensor Diagnostics",
                Badge = "Millisecond Telemetry",
                Description = "High-frequency surface and downhole sensor plots for dynamic vibration diagnosis.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide7_engineering_plots.png",
                CategoryColor = "#2563EB",
                AccentIcon = "Waveform"
            },
            new MarketingAdSlide
            {
                Index = 7,
                Title = "Autonomous Advisory Suite",
                Badge = "Next-Gen AI",
                Description = "Continuous AI guidance reducing non-productive time and accelerating well delivery.",
                ImageSource = "pack://application:,,,/DrillIntel;component/Assets/VuMaxPro/slide8_vumax_ai_suite.png",
                CategoryColor = "#0D9488",
                AccentIcon = "Brain"
            }
        };

        foreach (var s in slides)
        {
            AdSlides.Add(s);
        }

        CurrentSlideIndex = 0;
        CurrentAdSlide = AdSlides.Count > 0 ? AdSlides[0] : null;
    }

    private void OnDataChanged(object? sender, EventArgs e)
    {
        if (System.Windows.Application.Current?.Dispatcher?.CheckAccess() == false)
        {
            System.Windows.Application.Current.Dispatcher.InvokeAsync(RefreshAsync);
        }
        else
        {
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    public async Task RefreshAsync()
    {
        await LoadDataAsync();
    }

    public async Task LoadDataAsync()
    {
        if (_repository == null || _session?.IsProjectOpen != true)
        {
            HasData = false;
            RecentImports = "No project open";
            QcStatus = "N/A";
            return;
        }

        await _loadDataLock.WaitAsync();
        try
        {
            IsLoading = true;

            var projectWell = await _repository.GetProjectWellAsync();
            var timeLogs = await _repository.GetTimeLogsAsync();
            var depthLogs = await _repository.GetDepthLogsAsync();

            // Strict separation: prevent any cross-listing between Depthlogs and Timelogs
            var depthLogIds = new HashSet<string>(depthLogs.Select(dl => dl.ObjectID).Where(id => !string.IsNullOrEmpty(id)), StringComparer.OrdinalIgnoreCase);
            var depthTables = new HashSet<string>(depthLogs.Select(dl => dl.__dataTableName).Where(t => !string.IsNullOrEmpty(t)), StringComparer.OrdinalIgnoreCase);

            var filteredTimeLogs = timeLogs.Where(tl =>
                !depthLogIds.Contains(tl.ObjectID) &&
                (string.IsNullOrEmpty(tl.__dataTableName) || (!depthTables.Contains(tl.__dataTableName) && !tl.__dataTableName.StartsWith("depthLog", StringComparison.OrdinalIgnoreCase)))
            )
            .GroupBy(tl => !string.IsNullOrWhiteSpace(tl.ObjectID) ? tl.ObjectID : tl.__dataTableName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

            var timeLogIds = new HashSet<string>(filteredTimeLogs.Select(tl => tl.ObjectID).Where(id => !string.IsNullOrEmpty(id)), StringComparer.OrdinalIgnoreCase);
            var timeTables = new HashSet<string>(filteredTimeLogs.Select(tl => tl.__dataTableName).Where(t => !string.IsNullOrEmpty(t)), StringComparer.OrdinalIgnoreCase);

            var filteredDepthLogs = depthLogs.Where(dl =>
                !timeLogIds.Contains(dl.ObjectID) &&
                (string.IsNullOrEmpty(dl.__dataTableName) || (!timeTables.Contains(dl.__dataTableName) && !dl.__dataTableName.StartsWith("timeLog", StringComparison.OrdinalIgnoreCase)))
            )
            .GroupBy(dl => !string.IsNullOrWhiteSpace(dl.ObjectID) ? dl.ObjectID : dl.__dataTableName, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

            string dqiBadge = "DQI: N/A";
            string dqiBg = "#F1F5F9";
            string dqiFg = "#64748B";
            string dqiTip = "DQI Overall Index not calculated yet. Open DQI Explorer to process.";

            if (projectWell != null && !string.IsNullOrWhiteSpace(projectWell.ObjectID))
            {
                try
                {
                    var ds = _session.GetDataService();
                    if (ds != null && ds.TableExists("eVuMaxWellDQI"))
                    {
                        var safeWellId = projectWell.ObjectID.Replace("'", "''");
                        var countVal = ds.GetValue($"SELECT COUNT(*) FROM eVuMaxWellDQI WHERE WellId = '{safeWellId}';");
                        if (countVal != null && Convert.ToInt64(countVal) > 0)
                        {
                            var dqiRepo = new DQIRepository(_session);
                            var avg = await dqiRepo.GetWellAverageIndicesAsync(projectWell.ObjectID);
                            double overallDqi = avg.OverallAvg;
                            dqiBadge = $"DQI: {overallDqi:F2}%";
                            dqiTip = $"DQI Overall Index: {overallDqi:F2}% (Consistency: {avg.ConsistencyAvg:F2}%, Frequency: {avg.FrequencyAvg:F2}%, Accuracy: {avg.AccuracyAvg:F2}%)";
                            if (overallDqi >= 90.0)
                            {
                                dqiBg = "#DCFCE7";
                                dqiFg = "#15803D";
                            }
                            else if (overallDqi >= 75.0)
                            {
                                dqiBg = "#FEF3C7";
                                dqiFg = "#B45309";
                            }
                            else
                            {
                                dqiBg = "#FEE2E2";
                                dqiFg = "#B91C1C";
                            }
                        }
                    }
                }
                catch { }
            }

            string? prevSelectedLogId = (SelectedNode?.Tag as TimeLog)?.ObjectID;
            string? prevSelectedName = SelectedNode?.Name;

            WellTree.Clear();
            AvailableWells.Clear();

            if (projectWell != null)
            {
                SelectedWell = projectWell;
                AvailableWells.Add(projectWell);

                var wellNode = new WellTreeNode
                {
                    Name = projectWell.WellName,
                    Type = WellTreeNodeType.Well,
                    IconKind = "Factory",
                    IconColor = "#2196F3",
                    Badge = projectWell.FieldName,
                    DqiBadge = dqiBadge,
                    DqiBadgeBackground = dqiBg,
                    DqiBadgeForeground = dqiFg,
                    DqiToolTip = dqiTip,
                    Tag = projectWell,
                    IsExpanded = true
                };

                // Timelogs category
                var timeFolder = new WellTreeNode
                {
                    Name = "Timelogs",
                    Type = WellTreeNodeType.Folder,
                    IconKind = "ClockOutline",
                    IconColor = "#FF9800",
                    Badge = $"({filteredTimeLogs.Count})",
                    IsExpanded = true
                };

                foreach (var tl in filteredTimeLogs)
                {
                    timeFolder.Children.Add(new WellTreeNode
                    {
                        Name = !string.IsNullOrWhiteSpace(tl.nameLog) ? tl.nameLog : tl.ObjectID,
                        Type = WellTreeNodeType.TimeLog,
                        IconKind = "FileClockOutline",
                        IconColor = "#FF9800",
                        Subtitle = !string.IsNullOrWhiteSpace(tl.description) ? tl.description : tl.creationDate,
                        Tag = tl,
                        IsExpanded = false
                    });
                }
                wellNode.Children.Add(timeFolder);

                // Depthlogs category
                var depthFolder = new WellTreeNode
                {
                    Name = "Depthlogs",
                    Type = WellTreeNodeType.Folder,
                    IconKind = "FormatVerticalAlignBottom",
                    IconColor = "#9C27B0",
                    Badge = $"({filteredDepthLogs.Count})",
                    IsExpanded = true
                };

                foreach (var dl in filteredDepthLogs)
                {
                    depthFolder.Children.Add(new WellTreeNode
                    {
                        Name = !string.IsNullOrWhiteSpace(dl.nameLog) ? dl.nameLog : dl.ObjectID,
                        Type = WellTreeNodeType.DepthLog,
                        IconKind = "FileDocumentOutline",
                        IconColor = "#9C27B0",
                        Subtitle = !string.IsNullOrWhiteSpace(dl.description) ? dl.description : dl.creationDate,
                        Tag = dl,
                        IsExpanded = false
                    });
                }
                wellNode.Children.Add(depthFolder);

                WellTree.Add(wellNode);
                HasData = true;

                if (!string.IsNullOrEmpty(prevSelectedLogId) || !string.IsNullOrEmpty(prevSelectedName))
                {
                    var matching = timeFolder.Children.FirstOrDefault(c =>
                        (c.Tag is TimeLog tl && !string.IsNullOrEmpty(prevSelectedLogId) && tl.ObjectID == prevSelectedLogId) ||
                        (!string.IsNullOrEmpty(prevSelectedName) && c.Name == prevSelectedName));
                    if (matching != null)
                    {
                        OnTreeNodeSelected(matching);
                    }
                }
            }
            else
            {
                HasData = false;
            }

            // Summary metrics
            int totalLogs = filteredTimeLogs.Count + filteredDepthLogs.Count;
            RecentImports = totalLogs > 0 
                ? $"{totalLogs} log{(totalLogs > 1 ? "s" : "")} in project" 
                : "No logs imported yet";

            static double? ResolveLogQc(double? persistedQcScore, string? description)
            {
                if (persistedQcScore.HasValue && double.IsFinite(persistedQcScore.Value))
                    return persistedQcScore.Value;

                return Services.ChannelValidationPolicy.TryParseQcFromDescription(description);
            }

            DateTime GetTimeLogDate(TimeLog t)
            {
                if (!string.IsNullOrWhiteSpace(t.creationDate) && DateTime.TryParse(t.creationDate, out DateTime dt))
                    return dt;
                return DateTime.Now;
            }

            DateTime GetDepthLogDate(DepthLog d)
            {
                if (!string.IsNullOrWhiteSpace(d.creationDate) && DateTime.TryParse(d.creationDate, out DateTime dt))
                    return dt;
                return DateTime.Now;
            }

            var scoredQc = filteredTimeLogs.Select(t => ResolveLogQc(t.QcScore, t.description))
                .Concat(filteredDepthLogs.Select(d => ResolveLogQc(d.QcScore, d.description)))
                .Where(q => q.HasValue)
                .Select(q => q!.Value)
                .ToList();

            if (scoredQc.Count > 0)
            {
                double avgQc = scoredQc.Average();
                QcStatus = $"{avgQc:F1}% - {(avgQc >= 90 ? "Excellent" : avgQc >= 75 ? "Good" : "Needs Review")}";
                QcColor = avgQc >= 90 ? "#4CAF50" : avgQc >= 75 ? "#FF9800" : "#F44336";
            }
            else
            {
                QcStatus = "N/A";
                QcColor = "#64748B";
            }

            // Activity Log
            ActivityLog.Clear();
            var combinedActivities = filteredTimeLogs
                .Select(t =>
                {
                    var tDate = GetTimeLogDate(t);
                    var tQc = ResolveLogQc(t.QcScore, t.description);
                    var qcDisplay = tQc.HasValue ? $"{tQc.Value:F1}%" : "N/A";
                    var tName = !string.IsNullOrWhiteSpace(t.nameLog) ? t.nameLog : t.ObjectID;
                    var wName = !string.IsNullOrWhiteSpace(t.nameWell) ? t.nameWell : t.__WellName;
                    return new { Text = $"{tDate:HH:mm} - Imported Timelog '{tName}' for {wName} (QC: {qcDisplay})", Date = tDate };
                })
                .Concat(filteredDepthLogs.Select(d =>
                {
                    var dDate = GetDepthLogDate(d);
                    var dQc = ResolveLogQc(d.QcScore, d.description);
                    var qcDisplay = dQc.HasValue ? $"{dQc.Value:F1}%" : "N/A";
                    var dName = !string.IsNullOrWhiteSpace(d.nameLog) ? d.nameLog : d.ObjectID;
                    var wName = !string.IsNullOrWhiteSpace(d.nameWell) ? d.nameWell : d.__WellName;
                    return new { Text = $"{dDate:HH:mm} - Imported Depthlog '{dName}' for {wName} (QC: {qcDisplay})", Date = dDate };
                }))
                .OrderByDescending(x => x.Date)
                .Take(10);

            foreach (var item in combinedActivities)
            {
                ActivityLog.Add(item.Text);
            }

            if (ActivityLog.Count == 0)
            {
                ActivityLog.Add("Ready. Use 'Data Import' from the ribbon to import timelogs or depthlogs.");
            }
        }
        catch (Exception ex)
        {
            RecentImports = "Error loading data";
            QcStatus = ex.Message;
            QcColor = "#F44336";
        }
        finally
        {
            IsLoading = false;
            _loadDataLock.Release();
        }
    }

    public void OnTreeNodeSelected(WellTreeNode? node)
    {
        SelectedNode = node;
        if (node == null) return;

        if (node.Tag is Well well)
        {
            SelectedWell = AvailableWells.FirstOrDefault(w => w.WellName.Equals(well.WellName, StringComparison.OrdinalIgnoreCase)) ?? well;
        }
        else if (node.Tag is TimeLog timeLog)
        {
            var wellName = !string.IsNullOrWhiteSpace(timeLog.nameWell) ? timeLog.nameWell : timeLog.__WellName;
            SelectedWell = AvailableWells.FirstOrDefault(w => w.WellName.Equals(wellName, StringComparison.OrdinalIgnoreCase));
        }
        else if (node.Tag is DepthLog depthLog)
        {
            var wellName = !string.IsNullOrWhiteSpace(depthLog.nameWell) ? depthLog.nameWell : depthLog.__WellName;
            SelectedWell = AvailableWells.FirstOrDefault(w => w.WellName.Equals(wellName, StringComparison.OrdinalIgnoreCase));
        }
    }

    [ObservableProperty]
    private WellTreeNode? _contextSelectedNode;

    public DataTable? LastLoadedLogData { get; private set; }
    public string? LastLoadedLogType { get; private set; }
    public string? LastLoadedLogName { get; private set; }
    public WellInformationViewModel? LastEditWellViewModel { get; private set; }

    public Func<ViewLogDataViewModel, bool?>? OpenViewDataDialogHandler { get; set; }
    public Func<WellInformationViewModel, bool?>? OpenEditWellDialogHandler { get; set; }

    [RelayCommand]
    public async Task EditObjectAsync(WellTreeNode? targetNode = null)
    {
        if (_session?.IsProjectOpen != true || _repository == null) return;
        var currentWell = await _repository.GetProjectWellAsync();
        WellInformationViewModel vm;
        if (currentWell != null)
        {
            vm = new WellInformationViewModel(currentWell);
        }
        else
        {
            string suggestedWellName = _session.ProjectName ?? "New Well";
            var timeLogs = await _repository.GetTimeLogsAsync();
            var depthLogs = await _repository.GetDepthLogsAsync();
            suggestedWellName = timeLogs.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.nameWell))?.nameWell
                             ?? timeLogs.FirstOrDefault(t => !string.IsNullOrWhiteSpace(t.__WellName))?.__WellName
                             ?? depthLogs.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.nameWell))?.nameWell
                             ?? depthLogs.FirstOrDefault(d => !string.IsNullOrWhiteSpace(d.__WellName))?.__WellName
                             ?? suggestedWellName;
            vm = new WellInformationViewModel(suggestedWellName, "General Field");
        }
        LastEditWellViewModel = vm;

        bool? result = false;
        if (OpenEditWellDialogHandler != null)
        {
            result = OpenEditWellDialogHandler(vm);
        }
        else if (System.Windows.Application.Current != null)
        {
            var window = new DrillIntel.Views.WellInformationWindow
            {
                DataContext = vm,
                Owner = System.Windows.Application.Current?.MainWindow
            };
            result = window.ShowDialog();
        }

        if (result == true)
        {
            var wellToSave = currentWell ?? new Well();
            vm.ApplyToWell(wellToSave);
            if (string.IsNullOrWhiteSpace(wellToSave.ObjectID))
            {
                wellToSave.ObjectID = Guid.NewGuid().ToString();
            }
            if (wellToSave.wellbores.Count == 0)
            {
                var wellboreId = Guid.NewGuid().ToString();
                var wellbore = new Wellbore
                {
                    ObjectID = wellboreId,
                    WellID = wellToSave.ObjectID,
                    nameWell = wellToSave.name,
                    name = wellToSave.name
                };
                wellToSave.wellbores[wellboreId] = wellbore;
                wellToSave.__timeLogWellboreID = wellboreId;
            }
            await _repository.SaveProjectWellAsync(wellToSave);
            _session?.NotifyDataChanged();
            await RefreshAsync();
        }
    }

    [RelayCommand]
    public async Task EditWellAsync(WellTreeNode? targetNode = null)
    {
        await EditObjectAsync(targetNode);
    }

    public EditTimeLogViewModel? LastEditTimeLogViewModel { get; private set; }
    public Func<EditTimeLogViewModel, bool?>? OpenEditTimeLogDialogHandler { get; set; }

    [RelayCommand]
    public async Task EditTimeLogAsync(WellTreeNode? targetNode = null)
    {
        var node = targetNode ?? ContextSelectedNode ?? SelectedNode;
        if (node == null || _session?.IsProjectOpen != true || _repository == null) return;

        TimeLog? targetLog = node.Tag as TimeLog
            ?? (node.Children.Count > 0 ? node.Children[0].Tag as TimeLog : null);

        string logId = targetLog?.ObjectID ?? string.Empty;
        if (string.IsNullOrWhiteSpace(logId))
        {
            var timeLogs = await _repository.GetTimeLogsAsync();
            targetLog = timeLogs.FirstOrDefault(t => t.ObjectID == node.Name || t.nameLog == node.Name)
                     ?? timeLogs.FirstOrDefault();
            logId = targetLog?.ObjectID ?? node.Name;
        }

        var vm = new EditTimeLogViewModel(_session, _repository, logId, targetLog);
        await vm.InitializeAsync();
        LastEditTimeLogViewModel = vm;

        bool? result = false;
        if (OpenEditTimeLogDialogHandler != null)
        {
            result = OpenEditTimeLogDialogHandler(vm);
        }
        else if (System.Windows.Application.Current != null)
        {
            var window = new DrillIntel.Views.EditTimeLogWindow
            {
                DataContext = vm,
                Owner = System.Windows.Application.Current?.MainWindow
            };
            result = window.ShowDialog();
        }

        if (result == true)
        {
            node?.NotifyLinkedStatusChanged();
            _session?.NotifyDataChanged();
            await RefreshAsync();
        }
    }

    public EditDepthLogViewModel? LastEditDepthLogViewModel { get; private set; }
    public Func<EditDepthLogViewModel, bool?>? OpenEditDepthLogDialogHandler { get; set; }

    [RelayCommand]
    public async Task EditDepthLogAsync(WellTreeNode? targetNode = null)
    {
        var node = targetNode ?? ContextSelectedNode ?? SelectedNode;
        if (node == null || _session?.IsProjectOpen != true || _repository == null) return;

        DepthLog? targetLog = node.Tag as DepthLog
            ?? (node.Children.Count > 0 ? node.Children[0].Tag as DepthLog : null);

        string logId = targetLog?.ObjectID ?? string.Empty;
        if (string.IsNullOrWhiteSpace(logId))
        {
            var depthLogs = await _repository.GetDepthLogsAsync();
            targetLog = depthLogs.FirstOrDefault(t => t.ObjectID == node.Name || t.nameLog == node.Name)
                     ?? depthLogs.FirstOrDefault();
            logId = targetLog?.ObjectID ?? node.Name;
        }

        var vm = new EditDepthLogViewModel(_session, _repository, logId, targetLog);
        await vm.InitializeAsync();
        LastEditDepthLogViewModel = vm;

        bool? result = false;
        if (OpenEditDepthLogDialogHandler != null)
        {
            result = OpenEditDepthLogDialogHandler(vm);
        }
        else if (System.Windows.Application.Current != null)
        {
            var window = new DrillIntel.Views.EditDepthLogWindow
            {
                DataContext = vm,
                Owner = System.Windows.Application.Current?.MainWindow
            };
            result = window.ShowDialog();
        }

        if (result == true)
        {
            _session?.NotifyDataChanged();
            await RefreshAsync();
        }
    }

    public Func<string, string, bool>? ConfirmDeleteHandler { get; set; }

    [RelayCommand]
    public Task DeleteTimeLogAsync(WellTreeNode? targetNode = null)
        => DeleteLogAsync(targetNode, isTimeLog: true);

    [RelayCommand]
    public Task DeleteDepthLogAsync(WellTreeNode? targetNode = null)
        => DeleteLogAsync(targetNode, isTimeLog: false);

    private async Task DeleteLogAsync(WellTreeNode? targetNode, bool isTimeLog)
    {
        var node = targetNode ?? ContextSelectedNode ?? SelectedNode;
        if (node == null || _session?.IsProjectOpen != true || _repository == null) return;

        TimeLog? targetTimeLog = null;
        DepthLog? targetDepthLog = null;
        string displayName;

        if (isTimeLog)
        {
            targetTimeLog = node.Tag as TimeLog;
            if (targetTimeLog == null)
            {
                var timeLogs = await _repository.GetTimeLogsAsync();
                targetTimeLog = timeLogs.FirstOrDefault(t => t.ObjectID == node.Name || t.nameLog == node.Name);
            }
            if (targetTimeLog == null) return;
            displayName = string.IsNullOrWhiteSpace(targetTimeLog.nameLog) ? node.Name : targetTimeLog.nameLog;
        }
        else
        {
            targetDepthLog = node.Tag as DepthLog;
            if (targetDepthLog == null)
            {
                var depthLogs = await _repository.GetDepthLogsAsync();
                targetDepthLog = depthLogs.FirstOrDefault(d => d.ObjectID == node.Name || d.nameLog == node.Name);
            }
            if (targetDepthLog == null) return;
            displayName = string.IsNullOrWhiteSpace(targetDepthLog.nameLog) ? node.Name : targetDepthLog.nameLog;
        }

        string logKind = isTimeLog ? "Timelog" : "Depthlog";
        string caption = $"Delete {logKind}";
        string message = $"Are you sure you want to delete {logKind.ToLowerInvariant()} \"{displayName}\"?\n\nThis will permanently remove the {logKind.ToLowerInvariant()} and all of its stored data from the database.";

        bool confirmed;
        if (ConfirmDeleteHandler != null)
        {
            confirmed = ConfirmDeleteHandler(message, caption);
        }
        else if (System.Windows.Application.Current != null)
        {
            confirmed = System.Windows.MessageBox.Show(
                message,
                caption,
                System.Windows.MessageBoxButton.YesNo,
                System.Windows.MessageBoxImage.Warning,
                System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes;
        }
        else
        {
            confirmed = false;
        }

        if (!confirmed) return;

        try
        {
            if (isTimeLog)
                await _repository.DeleteTimeLogAsync(targetTimeLog!);
            else
                await _repository.DeleteDepthLogAsync(targetDepthLog!);
        }
        catch (Exception ex)
        {
            if (ConfirmDeleteHandler == null && System.Windows.Application.Current != null)
            {
                System.Windows.MessageBox.Show(
                    $"Failed to delete {logKind.ToLowerInvariant()} \"{displayName}\":\n{ex.Message}",
                    caption,
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Error);
            }
            return;
        }

        if (ReferenceEquals(ContextSelectedNode, node))
            ContextSelectedNode = null;
        if (ReferenceEquals(SelectedNode, node))
            SelectedNode = null;

        _session?.NotifyDataChanged();
        await RefreshAsync();
    }

    [RelayCommand]
    public async Task ViewDataAsync(WellTreeNode? targetNode = null)
    {
        var node = targetNode ?? ContextSelectedNode ?? SelectedNode;
        if (node == null || _repository == null || _session?.IsProjectOpen != true) return;

        bool isDepthLog = node.IsDepthLogNode;
        bool isTimeLog = node.IsTimeLogNode;

        if (!isDepthLog && !isTimeLog) return;

        string logType = isDepthLog ? "DepthLog" : "TimeLog";
        string? targetTableName = null;
        string logName = string.Empty;

        if (isDepthLog)
        {
            DepthLog? targetLog = node.Tag as DepthLog
                ?? SelectedNode?.Tag as DepthLog
                ?? (node.Children.Count > 0 ? node.Children[0].Tag as DepthLog : null);

            if (targetLog == null)
            {
                var depthLogs = await _repository.GetDepthLogsAsync();
                targetLog = depthLogs.FirstOrDefault();
            }

            if (targetLog != null)
            {
                targetTableName = targetLog.__dataTableName;
                logName = !string.IsNullOrWhiteSpace(targetLog.nameLog) ? targetLog.nameLog : targetLog.ObjectID;
            }
            else
            {
                logName = "Depthlogs";
            }
        }
        else if (isTimeLog)
        {
            TimeLog? targetLog = node.Tag as TimeLog
                ?? SelectedNode?.Tag as TimeLog
                ?? (node.Children.Count > 0 ? node.Children[0].Tag as TimeLog : null);

            if (targetLog == null)
            {
                var timeLogs = await _repository.GetTimeLogsAsync();
                targetLog = timeLogs.FirstOrDefault();
            }

            if (targetLog != null)
            {
                targetTableName = targetLog.__dataTableName;
                logName = !string.IsNullOrWhiteSpace(targetLog.nameLog) ? targetLog.nameLog : targetLog.ObjectID;
            }
            else
            {
                logName = "Timelogs";
            }
        }

        if (string.IsNullOrWhiteSpace(targetTableName))
        {
            LastLoadedLogData = null;
            LastLoadedLogType = logType;
            LastLoadedLogName = logName;

            if (System.Windows.Application.Current != null && OpenViewDataDialogHandler == null)
            {
                System.Windows.MessageBox.Show(
                    $"No {logType} data available in this project yet. Please import a {logType} first.",
                    "No Data Available",
                    System.Windows.MessageBoxButton.OK,
                    System.Windows.MessageBoxImage.Information);
            }
            return;
        }

        var dataTable = await _repository.GetLogDataTableAsync(targetTableName, limitRows: 1000);
        LastLoadedLogData = dataTable;
        LastLoadedLogType = logType;
        LastLoadedLogName = logName;

        var viewLogVm = new ViewLogDataViewModel(
            dataTable,
            logType,
            logName,
            targetTableName,
            SelectedWell?.WellName ?? "Unknown Well");

        if (OpenViewDataDialogHandler != null)
        {
            OpenViewDataDialogHandler(viewLogVm);
        }
        else if (System.Windows.Application.Current != null)
        {
            var window = new DrillIntel.Views.ViewLogDataWindow
            {
                DataContext = viewLogVm,
                Owner = System.Windows.Application.Current?.MainWindow
            };
            viewLogVm.RequestClose += () => window.Close();
            window.ShowDialog();
        }
    }

    public Func<PrimaryLogMissingStatus, bool, PrimaryLogPromptAction>? PrimaryLogPromptHandler { get; set; }

    private async Task<bool> EnsurePrimaryLogsBeforeActionAsync()
    {
        if (_session == null || !_session.IsProjectOpen) return false;

        return await PrimaryLogCheckService.PromptIfMissingAsync(
            _session,
            isProjectOpenTrigger: false,
            promptHandler: PrimaryLogPromptHandler,
            openTimeLogEditor: async log =>
            {
                bool saved = await PrimaryLogCheckService.ShowDefaultTimeLogEditorAsync(_session, log);
                if (saved) await RefreshAsync();
                return saved;
            },
            openDepthLogEditor: async log =>
            {
                bool saved = await PrimaryLogCheckService.ShowDefaultDepthLogEditorAsync(_session, log);
                if (saved) await RefreshAsync();
                return saved;
            });
    }

    [RelayCommand]
    public async Task RecalculateRigState(WellTreeNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (targetNode == null) return;

        TimeLog? timeLog = null;
        if (targetNode.Tag is TimeLog tl)
        {
            timeLog = tl;
        }

        if (timeLog == null || _session == null || !_session.IsProjectOpen)
        {
            System.Windows.MessageBox.Show("Please select a valid Timelog from an open project to recalculate rig states.",
                "Recalculate Rig State", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        if (!await EnsurePrimaryLogsBeforeActionAsync()) return;

        var vm = new RecalculateRigStateViewModel(_session, timeLog);
        var window = new DrillIntel.Views.RecalculateRigStateWindow
        {
            DataContext = vm,
            Owner = System.Windows.Application.Current?.MainWindow
        };
        window.ShowDialog();
    }

    [RelayCommand]
    public async Task ProcessTagCreation(WellTreeNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (_session == null || !_session.IsProjectOpen) return;
        if (!await EnsurePrimaryLogsBeforeActionAsync()) return;

        TimeLog? timeLog = null;
        Well? well = SelectedWell;

        if (targetNode?.Tag is TimeLog tl)
        {
            timeLog = tl;
        }
        else if (targetNode?.Tag is Well w)
        {
            well = w;
        }

        var vm = new ProcessTagCreationViewModel(_session, well, timeLog);
        var window = new DrillIntel.Views.ProcessTagCreationWindow
        {
            DataContext = vm,
            Owner = System.Windows.Application.Current?.MainWindow
        };
        if (window.ShowDialog() == true)
        {
            _ = RefreshAsync();
        }
    }

    [RelayCommand]
    public async Task ViewTagGraph(WellTreeNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (_session == null || !_session.IsProjectOpen) return;
        if (!await EnsurePrimaryLogsBeforeActionAsync()) return;

        string? wellId = null;
        if (targetNode?.Tag is TimeLog tl) wellId = tl.WellID;
        else if (targetNode?.Tag is Well w) wellId = w.ObjectID;
        else if (SelectedWell != null) wellId = SelectedWell.ObjectID;

        var vm = new TagVisualizerViewModel(_session, wellId);
        var window = new DrillIntel.Views.TagVisualizerWindow
        {
            DataContext = vm,
            Owner = System.Windows.Application.Current?.MainWindow
        };
        if (window.ShowDialog() == true || vm.HasUnsavedChanges)
        {
            _ = RefreshAsync();
        }
    }

    public Func<SyncDataWithParentTimelogViewModel, bool?>? OpenSyncDataDialogHandler { get; set; }

    public bool CanSyncDataToParentTimelog(WellTreeNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (targetNode == null) return false;
        if (_session == null || !_session.IsProjectOpen) return false;
        return targetNode.IsLinkedTimeLog;
    }

    [RelayCommand(CanExecute = nameof(CanSyncDataToParentTimelog))]
    public async Task SyncDataToParentTimelog(WellTreeNode? node)
    {
        var targetNode = node ?? SelectedNode;
        if (targetNode == null || !CanSyncDataToParentTimelog(targetNode)) return;
        if (!await EnsurePrimaryLogsBeforeActionAsync()) return;

        TimeLog? timeLog = targetNode.Tag as TimeLog;
        if (timeLog == null && _repository != null)
        {
            var timeLogs = await _repository.GetTimeLogsAsync();
            timeLog = timeLogs.FirstOrDefault(t => t.ObjectID == targetNode.Name || t.nameLog == targetNode.Name);
        }

        if (timeLog != null && string.IsNullOrWhiteSpace(timeLog.nameLog) && !string.IsNullOrWhiteSpace(targetNode.Name))
        {
            timeLog.nameLog = targetNode.Name;
        }

        if (timeLog == null || _session == null || !_session.IsProjectOpen)
        {
            System.Windows.MessageBox.Show("Please select a valid Timelog from an open project to sync data.",
                "Sync Data with Parent Timelog", System.Windows.MessageBoxButton.OK, System.Windows.MessageBoxImage.Information);
            return;
        }

        var vm = new SyncDataWithParentTimelogViewModel(_session, timeLog, _repository);
        await vm.InitializeAsync();

        if (OpenSyncDataDialogHandler != null)
        {
            OpenSyncDataDialogHandler(vm);
            return;
        }

        if (System.Windows.Application.Current != null)
        {
            var window = new DrillIntel.Views.SyncDataWithParentTimelogWindow
            {
                DataContext = vm,
                Owner = System.Windows.Application.Current?.MainWindow
            };
            window.ShowDialog();
        }
    }

    [RelayCommand]
    public void NextAdSlide()
    {
        if (AdSlides.Count == 0) return;
        CurrentSlideIndex = (CurrentSlideIndex + 1) % AdSlides.Count;
        UpdateActiveSlide();
    }

    [RelayCommand]
    public void PreviousAdSlide()
    {
        if (AdSlides.Count == 0) return;
        CurrentSlideIndex = (CurrentSlideIndex - 1 + AdSlides.Count) % AdSlides.Count;
        UpdateActiveSlide();
    }

    [RelayCommand]
    public void SelectAdSlide(int index)
    {
        if (index >= 0 && index < AdSlides.Count)
        {
            CurrentSlideIndex = index;
            UpdateActiveSlide();
        }
    }

    [RelayCommand]
    public void ToggleAutoScroll()
    {
        IsAutoScrollPaused = !IsAutoScrollPaused;
    }

    [RelayCommand]
    public void PauseAdScroll()
    {
        IsAutoScrollPaused = true;
    }

    [RelayCommand]
    public void ResumeAdScroll()
    {
        IsAutoScrollPaused = false;
    }

    public Func<AdvertisementFullscreenViewModel, bool?>? OpenFullscreenAdDialogHandler { get; set; }

    [RelayCommand]
    public void OpenFullscreenAdDialog()
    {
        PauseAdScroll();

        var vm = new AdvertisementFullscreenViewModel(AdSlides, CurrentSlideIndex);
        bool? result = false;

        if (OpenFullscreenAdDialogHandler != null)
        {
            result = OpenFullscreenAdDialogHandler(vm);
        }
        else if (System.Windows.Application.Current != null)
        {
            try
            {
                var window = new DrillIntel.Views.AdvertisementFullscreenWindow
                {
                    DataContext = vm
                };
                if (System.Windows.Application.Current.MainWindow != null &&
                    System.Windows.Application.Current.MainWindow.IsVisible)
                {
                    window.Owner = System.Windows.Application.Current.MainWindow;
                }
                result = window.ShowDialog();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Error showing AdvertisementFullscreenWindow: {ex}");
            }
        }

        // Sync back current slide from the fullscreen dialog
        SelectAdSlide(vm.CurrentSlideIndex);
        ResumeAdScroll();
    }

    private void UpdateActiveSlide()
    {
        for (int i = 0; i < AdSlides.Count; i++)
        {
            AdSlides[i].IsActive = (i == CurrentSlideIndex);
        }

        CurrentAdSlide = (CurrentSlideIndex >= 0 && CurrentSlideIndex < AdSlides.Count)
            ? AdSlides[CurrentSlideIndex]
            : null;
    }

    [RelayCommand]
    public void OpenEtechWebsite(string? url = null)
    {
        try
        {
            var targetUrl = !string.IsNullOrWhiteSpace(url)
                ? url
                : (CurrentAdSlide?.TargetUrl ?? "https://etechinter.com/products/vumaxpro-real-time-drilling-intelligence/");

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = targetUrl,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[DashboardViewModel] Error opening website: {ex}");
        }
    }
}

