using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DrillIntel.Data.Objects.DataObjects.Models;

namespace DrillIntel.Models;

public enum WellTreeNodeType
{
    Well,
    Folder,
    TimeLog,
    DepthLog
}

public partial class WellTreeNode : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDepthLogNode))]
    [NotifyPropertyChangedFor(nameof(IsTimeLogNode))]
    [NotifyPropertyChangedFor(nameof(IsWellNode))]
    [NotifyPropertyChangedFor(nameof(IsLogNode))]
    [NotifyPropertyChangedFor(nameof(HasContextMenu))]
    [NotifyPropertyChangedFor(nameof(IsLinkedTimeLog))]
    private string _name = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDepthLogNode))]
    [NotifyPropertyChangedFor(nameof(IsTimeLogNode))]
    [NotifyPropertyChangedFor(nameof(IsWellNode))]
    [NotifyPropertyChangedFor(nameof(IsLogNode))]
    [NotifyPropertyChangedFor(nameof(HasContextMenu))]
    [NotifyPropertyChangedFor(nameof(IsLinkedTimeLog))]
    [NotifyPropertyChangedFor(nameof(IsPrimary))]
    private WellTreeNodeType _type;

    public bool IsWellNode => Type == WellTreeNodeType.Well;

    public bool IsDepthLogNode => Type == WellTreeNodeType.DepthLog;

    public bool IsTimeLogNode => Type == WellTreeNodeType.TimeLog;

    public bool IsLogNode => IsDepthLogNode || IsTimeLogNode;

    public bool HasContextMenu => IsWellNode || IsDepthLogNode || IsTimeLogNode;

    public bool IsLinkedTimeLog
    {
        get
        {
            if (Type != WellTreeNodeType.TimeLog) return false;
            if (Tag is TimeLog tl)
            {
                return tl.LinkToParent &&
                       !string.IsNullOrWhiteSpace(tl.LinkWellID) &&
                       !string.IsNullOrWhiteSpace(tl.LinkWellboreID) &&
                       !string.IsNullOrWhiteSpace(tl.LinkLogID) &&
                       (string.IsNullOrWhiteSpace(tl.ObjectID) || !tl.LinkLogID.Equals(tl.ObjectID, StringComparison.OrdinalIgnoreCase));
            }
            return false;
        }
    }

    public bool IsPrimary =>
        (Type == WellTreeNodeType.TimeLog && Tag is TimeLog tl && tl.PrimaryLog) ||
        (Type == WellTreeNodeType.DepthLog && Tag is DepthLog dl && dl.PrimaryLog);

    public void NotifyLinkedStatusChanged()
    {
        OnPropertyChanged(nameof(IsLinkedTimeLog));
        OnPropertyChanged(nameof(IsPrimary));
    }

    public void NotifyPrimaryStatusChanged()
    {
        OnPropertyChanged(nameof(IsPrimary));
    }

    [ObservableProperty]
    private string _iconKind = "File";

    [ObservableProperty]
    private string _iconColor = "#2196F3";

    [ObservableProperty]
    private string _subtitle = string.Empty;

    [ObservableProperty]
    private string _badge = string.Empty;

    [ObservableProperty]
    private string _dqiBadge = string.Empty;

    [ObservableProperty]
    private string _dqiBadgeBackground = "#F1F5F9";

    [ObservableProperty]
    private string _dqiBadgeForeground = "#475569";

    [ObservableProperty]
    private string _dqiToolTip = string.Empty;

    [ObservableProperty]
    private bool _isExpanded = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLinkedTimeLog))]
    [NotifyPropertyChangedFor(nameof(IsPrimary))]
    private object? _tag;

    public ObservableCollection<WellTreeNode> Children { get; } = new();
}

