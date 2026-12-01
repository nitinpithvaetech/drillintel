namespace DrillIntel.Licensing.Client;

public enum PremiumFeature
{
    NewReportGeneration,
    PremiumCharts,
    CreateProject,
    ImportData
}

/// <summary>
/// UI-layer allow-list for licensed features. Read-only viewing of existing projects and charts
/// remains available even when commercial creation/import features are restricted.
/// </summary>
public sealed class FeatureGate
{
    private readonly IReadOnlySet<PremiumFeature> _enabledFeatures;

    public static FeatureGate Unrestricted { get; } = new(Enum.GetValues<PremiumFeature>());
    public static FeatureGate ReadOnly { get; } = new([PremiumFeature.NewReportGeneration, PremiumFeature.PremiumCharts]);
    public static FeatureGate Empty { get; } = new(Array.Empty<PremiumFeature>());

    public FeatureGate(IEnumerable<PremiumFeature> enabledFeatures) =>
        _enabledFeatures = new HashSet<PremiumFeature>(enabledFeatures ?? throw new ArgumentNullException(nameof(enabledFeatures)));

    public bool IsEnabled(PremiumFeature feature) =>
        Enum.IsDefined(feature) && _enabledFeatures.Contains(feature);
}
