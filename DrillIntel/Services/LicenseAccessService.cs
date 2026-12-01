using System;
using System.Threading;
using System.Threading.Tasks;
using DrillIntel.Licensing.Client;
using DrillIntel.Licensing.Core.Verification;

namespace DrillIntel.Services;

public interface ILicenseAccessService
{
    bool IsRestricted { get; }
    bool CanCreateProject { get; }
    bool CanImportData { get; }
    FeatureGate FeatureGate { get; }
    string LicenseInformation { get; }
    string BannerText { get; }
    bool IsBannerVisible { get; }
    bool IsRestrictionWarningBanner { get; }
    string RestrictionReasonMessage { get; }
    string? StoredLicenseId { get; }
    string? StoredLicenseStatusSummary { get; }

    event EventHandler? StateChanged;

    void Initialize();
    Task RefreshAsync(CancellationToken cancellationToken = default);
    void ApplyVerifiedLicense(LicenseVerificationResult result, bool isDevelopment);
    void EvaluateRuntimeExpiration();
}

/// <summary>
/// Centralizes license and free-trial evaluation using Option B (Read-Only mode):
/// when a license or trial expires, creating new projects and importing new data
/// are disabled while existing projects remain viewable.
/// </summary>
public sealed class LicenseAccessService : ILicenseAccessService
{
    private const int ExpiringSoonThresholdDays = 7;

    private readonly Func<DateTimeOffset> _utcNow;
    private readonly bool _isDebugBuild;
    private readonly Func<DateTimeOffset, FreeTrialStatus> _startOrContinueTrial;
    private readonly Func<bool> _hasProductionPackage;
    private readonly Func<bool> _hasDevelopmentBundle;
    private readonly Func<DateTimeOffset, CancellationToken, Task<LicenseVerificationResult?>> _verifyProductionAsync;
    private readonly Func<DateTimeOffset, CancellationToken, Task<LicenseVerificationResult?>> _verifyDevelopmentAsync;
    private readonly SemaphoreSlim _refreshLock = new(1, 1);

    private DateTimeOffset? _trialExpiresAtUtc;
    private bool _isTrialActive;
    private DateTimeOffset? _activeLicenseExpiryUtc;
    private DateTimeOffset? _activeActivationExpiryUtc;
    private string? _activeLicenseId;
    private bool _activeIsDevelopment;
    private bool _hasInitialized;

    public bool IsRestricted { get; private set; }
    public FeatureGate FeatureGate { get; private set; } = FeatureGate.Unrestricted;
    public bool CanCreateProject => !IsRestricted && FeatureGate.IsEnabled(PremiumFeature.CreateProject);
    public bool CanImportData => !IsRestricted && FeatureGate.IsEnabled(PremiumFeature.ImportData);
    public string LicenseInformation { get; private set; } = "License: Not activated";
    public string BannerText { get; private set; } = string.Empty;
    public bool IsBannerVisible { get; private set; }
    public bool IsRestrictionWarningBanner { get; private set; }
    public string RestrictionReasonMessage { get; private set; } = string.Empty;
    public string? StoredLicenseId { get; private set; }
    public string? StoredLicenseStatusSummary { get; private set; }

    public event EventHandler? StateChanged;

    public LicenseAccessService()
        : this(
            utcNow: () => DateTimeOffset.UtcNow,
            isDebugBuild: IsCurrentBuildDebug(),
            startOrContinueTrial: FreeTrialStore.StartOrContinue,
            hasProductionPackage: () => ProductionActivationStore.HasStoredPackage,
            hasDevelopmentBundle: () => DevelopmentLicenseBundleStore.HasStoredBundle,
            verifyProductionAsync: VerifyProductionStoredWithDeviceKeyAsync,
            verifyDevelopmentAsync: VerifyDevelopmentStoredWithDeviceKeyAsync)
    {
    }

    internal LicenseAccessService(
        Func<DateTimeOffset> utcNow,
        bool isDebugBuild,
        Func<DateTimeOffset, FreeTrialStatus> startOrContinueTrial,
        Func<bool> hasProductionPackage,
        Func<bool> hasDevelopmentBundle,
        Func<DateTimeOffset, CancellationToken, Task<LicenseVerificationResult?>> verifyProductionAsync,
        Func<DateTimeOffset, CancellationToken, Task<LicenseVerificationResult?>> verifyDevelopmentAsync)
    {
        _utcNow = utcNow ?? throw new ArgumentNullException(nameof(utcNow));
        _isDebugBuild = isDebugBuild;
        _startOrContinueTrial = startOrContinueTrial ?? throw new ArgumentNullException(nameof(startOrContinueTrial));
        _hasProductionPackage = hasProductionPackage ?? throw new ArgumentNullException(nameof(hasProductionPackage));
        _hasDevelopmentBundle = hasDevelopmentBundle ?? throw new ArgumentNullException(nameof(hasDevelopmentBundle));
        _verifyProductionAsync = verifyProductionAsync ?? throw new ArgumentNullException(nameof(verifyProductionAsync));
        _verifyDevelopmentAsync = verifyDevelopmentAsync ?? throw new ArgumentNullException(nameof(verifyDevelopmentAsync));
    }

    private static bool IsCurrentBuildDebug()
    {
#if DEBUG
        return true;
#else
        return false;
#endif
    }

    private static async Task<LicenseVerificationResult?> VerifyProductionStoredWithDeviceKeyAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (!ProductionActivationStore.HasStoredPackage)
            return null;

        using var deviceKey = await Task.Run(DeviceKeyStore.OpenOrCreate, cancellationToken).ConfigureAwait(false);
        return await ProductionActivationStore.VerifyStoredAsync(
            deviceKey.PublicKeyHash, nowUtc, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<LicenseVerificationResult?> VerifyDevelopmentStoredWithDeviceKeyAsync(
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken)
    {
        if (!DevelopmentLicenseBundleStore.HasStoredBundle)
            return null;

        using var deviceKey = await Task.Run(DeviceKeyStore.OpenOrCreate, cancellationToken).ConfigureAwait(false);
        return await DevelopmentLicenseBundleStore.VerifyStoredAsync(
            deviceKey.PublicKeyHash, nowUtc, cancellationToken).ConfigureAwait(false);
    }

    public void Initialize()
    {
        if (_hasInitialized)
            return;

        _hasInitialized = true;
        if (HasAnyStoredLicensePackage())
        {
            // Wait for async verification before deciding trial vs. licensed state so a PC with an expired
            // license package never briefly behaves as an active free trial.
            LicenseInformation = "License: Checking activation...";
            RaiseStateChanged();
            return;
        }

        EvaluateTrialOrUnactivated(_utcNow());
        RaiseStateChanged();
    }

    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var nowUtc = _utcNow().ToUniversalTime();

            if (_hasProductionPackage())
            {
                try
                {
                    var result = await _verifyProductionAsync(nowUtc, cancellationToken).ConfigureAwait(false);
                    if (result is not null)
                    {
                        if (result.IsValid)
                            ApplyValidLicenseInternal(result, isDevelopment: false, nowUtc);
                        else
                            ApplyInvalidLicenseInternal(result, isDevelopment: false);

                        RaiseStateChanged();
                        return;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ApplyVerificationExceptionInternal(ex);
                    RaiseStateChanged();
                    return;
                }
            }

            if (_isDebugBuild && _hasDevelopmentBundle())
            {
                try
                {
                    var result = await _verifyDevelopmentAsync(nowUtc, cancellationToken).ConfigureAwait(false);
                    if (result is not null)
                    {
                        if (result.IsValid)
                            ApplyValidLicenseInternal(result, isDevelopment: true, nowUtc);
                        else
                            ApplyInvalidLicenseInternal(result, isDevelopment: true);

                        RaiseStateChanged();
                        return;
                    }
                }
                catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    ApplyVerificationExceptionInternal(ex);
                    RaiseStateChanged();
                    return;
                }
            }

            EvaluateTrialOrUnactivated(nowUtc);
            RaiseStateChanged();
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    public void ApplyVerifiedLicense(LicenseVerificationResult result, bool isDevelopment)
    {
        ArgumentNullException.ThrowIfNull(result);

        var nowUtc = _utcNow().ToUniversalTime();
        if (result.IsValid)
            ApplyValidLicenseInternal(result, isDevelopment, nowUtc);
        else
            ApplyInvalidLicenseInternal(result, isDevelopment);

        RaiseStateChanged();
    }

    public void EvaluateRuntimeExpiration()
    {
        var nowUtc = _utcNow().ToUniversalTime();

        if (_activeLicenseId is not null)
        {
            if (_activeLicenseExpiryUtc is { } licenseExpiry && nowUtc >= licenseExpiry)
            {
                ApplyRuntimeExpiryInternal(
                    _activeLicenseId,
                    LicenseFailureKind.LicenseExpired,
                    licenseExpiry,
                    _activeActivationExpiryUtc,
                    _activeIsDevelopment);
                RaiseStateChanged();
                return;
            }

            if (_activeActivationExpiryUtc is { } activationExpiry && nowUtc >= activationExpiry)
            {
                ApplyRuntimeExpiryInternal(
                    _activeLicenseId,
                    LicenseFailureKind.ActivationExpired,
                    _activeLicenseExpiryUtc,
                    activationExpiry,
                    _activeIsDevelopment);
                RaiseStateChanged();
                return;
            }

            UpdateValidLicenseBanner(nowUtc);
            return;
        }

        if (_isTrialActive && _trialExpiresAtUtc is { } trialExpiry && nowUtc >= trialExpiry)
        {
            ApplyTrialExpiredInternal();
            RaiseStateChanged();
        }
        else if (_isTrialActive && _trialExpiresAtUtc is { } activeTrialExpiry)
        {
            var remaining = activeTrialExpiry - nowUtc;
            var days = (int)Math.Ceiling(remaining.TotalDays);
            BannerText = $"Free Trial - {days} {(days == 1 ? "day" : "days")} Remaining";
            RaiseStateChanged();
        }
    }

    private bool HasAnyStoredLicensePackage() =>
        _hasProductionPackage() || (_isDebugBuild && _hasDevelopmentBundle());

    private void EvaluateTrialOrUnactivated(DateTimeOffset nowUtc)
    {
        ClearActiveLicenseTracking();

        if (_isDebugBuild)
        {
            _isTrialActive = false;
            _trialExpiresAtUtc = null;
            IsRestricted = false;
            FeatureGate = FeatureGate.Unrestricted;
            LicenseInformation = "License: Not activated";
            BannerText = string.Empty;
            IsBannerVisible = false;
            IsRestrictionWarningBanner = false;
            RestrictionReasonMessage = string.Empty;
            StoredLicenseId = null;
            StoredLicenseStatusSummary = null;
            return;
        }

        var trialStatus = _startOrContinueTrial(nowUtc);
        StoredLicenseId = null;
        if (trialStatus.IsExpired)
        {
            ApplyTrialExpiredInternal();
        }
        else
        {
            _isTrialActive = true;
            _trialExpiresAtUtc = trialStatus.ExpiresAtUtc;
            IsRestricted = false;
            FeatureGate = FeatureGate.Unrestricted;
            LicenseInformation = "License: Free trial active";
            BannerText = $"Free Trial - {trialStatus.DaysRemaining} {(trialStatus.DaysRemaining == 1 ? "day" : "days")} Remaining";
            IsBannerVisible = true;
            IsRestrictionWarningBanner = false;
            RestrictionReasonMessage = string.Empty;
            StoredLicenseStatusSummary = BannerText;
        }
    }

    private void ApplyValidLicenseInternal(LicenseVerificationResult result, bool isDevelopment, DateTimeOffset nowUtc)
    {
        _isTrialActive = false;
        _trialExpiresAtUtc = null;
        _activeLicenseId = result.LicenseId;
        _activeLicenseExpiryUtc = result.LicenseExpiryUtc;
        _activeActivationExpiryUtc = result.ActivationExpiryUtc;
        _activeIsDevelopment = isDevelopment;

        IsRestricted = false;
        FeatureGate = FeatureGate.Unrestricted;
        LicenseInformation = FormatValidLicenseInformation(result, isDevelopment);
        RestrictionReasonMessage = string.Empty;
        StoredLicenseId = result.LicenseId;
        StoredLicenseStatusSummary = LicenseInformation;
        UpdateValidLicenseBanner(nowUtc);
    }

    private void UpdateValidLicenseBanner(DateTimeOffset nowUtc)
    {
        DateTimeOffset? soonestExpiry = null;
        if (_activeLicenseExpiryUtc is { } licExp)
            soonestExpiry = licExp;
        if (_activeActivationExpiryUtc is { } actExp && (soonestExpiry is null || actExp < soonestExpiry))
            soonestExpiry = actExp;

        if (soonestExpiry is { } expiry)
        {
            var remaining = expiry - nowUtc;
            if (remaining > TimeSpan.Zero && remaining <= TimeSpan.FromDays(ExpiringSoonThresholdDays))
            {
                var days = Math.Max(1, (int)Math.Ceiling(remaining.TotalDays));
                BannerText = $"License Expiring Soon — {days} {(days == 1 ? "day" : "days")} remaining (until {expiry.ToLocalTime():yyyy-MM-dd}).";
                IsBannerVisible = true;
                IsRestrictionWarningBanner = false;
                return;
            }
        }

        BannerText = string.Empty;
        IsBannerVisible = false;
        IsRestrictionWarningBanner = false;
    }

    private void ApplyInvalidLicenseInternal(LicenseVerificationResult result, bool isDevelopment)
    {
        ClearActiveLicenseTracking();
        _isTrialActive = false;
        _trialExpiresAtUtc = null;

        IsRestricted = true;
        FeatureGate = FeatureGate.ReadOnly;
        IsBannerVisible = true;
        IsRestrictionWarningBanner = true;
        StoredLicenseId = result.LicenseId;

        var idLabel = string.IsNullOrWhiteSpace(result.LicenseId) ? "Installed license" : result.LicenseId;
        var devSuffix = isDevelopment ? " · Dev test" : string.Empty;

        switch (result.FailureKind)
        {
            case LicenseFailureKind.LicenseExpired:
            {
                var expiryText = result.LicenseExpiryUtc?.ToLocalTime().ToString("yyyy-MM-dd") ?? "unknown date";
                LicenseInformation = $"License: {idLabel} · Expired on {expiryText}{devSuffix}";
                BannerText = $"License Expired ({idLabel} ended {expiryText}) — Read-Only Mode: Creating new projects and importing new data are disabled. Existing projects remain accessible.";
                RestrictionReasonMessage = $"License '{idLabel}' expired on {expiryText}. New projects and data imports are disabled until a renewed license is activated.";
                StoredLicenseStatusSummary = $"Expired on {expiryText}";
                break;
            }
            case LicenseFailureKind.ActivationExpired:
            {
                var expiryText = result.ActivationExpiryUtc?.ToLocalTime().ToString("yyyy-MM-dd") ?? "unknown date";
                LicenseInformation = $"License: {idLabel} · Activation expired on {expiryText}{devSuffix}";
                BannerText = $"PC Activation Expired ({idLabel} ended {expiryText}) — Read-Only Mode: Creating new projects and importing new data are disabled. Refresh PC activation to continue.";
                RestrictionReasonMessage = $"PC activation for license '{idLabel}' expired on {expiryText}. New projects and data imports are disabled until activation is refreshed.";
                StoredLicenseStatusSummary = $"Activation expired on {expiryText}";
                break;
            }
            case LicenseFailureKind.NotYetStarted:
            {
                LicenseInformation = $"License: {idLabel} · Not active yet{devSuffix}";
                BannerText = $"License Not Active Yet ({idLabel}) — Read-Only Mode: Creating new projects and importing new data are disabled until the license start date.";
                RestrictionReasonMessage = $"License '{idLabel}' is not active yet. New projects and data imports are currently disabled.";
                StoredLicenseStatusSummary = "Not started yet";
                break;
            }
            case LicenseFailureKind.DeviceRevoked:
            {
                LicenseInformation = $"License: {idLabel} · Device revoked{devSuffix}";
                BannerText = $"Device Revoked ({idLabel}) — Read-Only Mode: This PC's activation has been revoked. Creating new projects and importing new data are disabled.";
                RestrictionReasonMessage = $"This PC's device key has been revoked for license '{idLabel}'. New projects and data imports are disabled.";
                StoredLicenseStatusSummary = "Device revoked";
                break;
            }
            default:
            {
                var reason = string.IsNullOrWhiteSpace(result.FailureReason) ? "Verification failed." : result.FailureReason;
                LicenseInformation = $"License: {idLabel} · Invalid{devSuffix}";
                BannerText = $"License Invalid ({idLabel}) — Read-Only Mode: {reason} Creating new projects and importing new data are disabled.";
                RestrictionReasonMessage = $"License '{idLabel}' is invalid ({reason}) New projects and data imports are disabled.";
                StoredLicenseStatusSummary = reason;
                break;
            }
        }
    }

    private void ApplyRuntimeExpiryInternal(
        string licenseId,
        LicenseFailureKind failureKind,
        DateTimeOffset? licenseExpiryUtc,
        DateTimeOffset? activationExpiryUtc,
        bool isDevelopment)
    {
        var failureReason = failureKind == LicenseFailureKind.ActivationExpired
            ? "This PC's activation has expired and must be refreshed."
            : "The license term has expired.";

        var syntheticResult = new LicenseVerificationResult(
            IsValid: false,
            FailureReason: failureReason,
            LicenseId: licenseId,
            AcceptedRevision: 0,
            EffectiveUtc: null,
            StateWasPersisted: false,
            Plan: null,
            LicenseExpiryUtc: licenseExpiryUtc,
            ActivationExpiryUtc: activationExpiryUtc,
            FailureKind: failureKind);

        ApplyInvalidLicenseInternal(syntheticResult, isDevelopment);
    }

    private void ApplyVerificationExceptionInternal(Exception ex)
    {
        ClearActiveLicenseTracking();
        _isTrialActive = false;
        _trialExpiresAtUtc = null;

        IsRestricted = true;
        FeatureGate = FeatureGate.ReadOnly;
        LicenseInformation = "License: Verification failed";
        BannerText = $"License Verification Failed — Read-Only Mode: {ex.Message} Creating new projects and importing new data are disabled.";
        IsBannerVisible = true;
        IsRestrictionWarningBanner = true;
        RestrictionReasonMessage = $"Stored license verification failed: {ex.Message}";
        StoredLicenseStatusSummary = "Verification failed";
    }

    private void ApplyTrialExpiredInternal()
    {
        ClearActiveLicenseTracking();
        _isTrialActive = false;
        _trialExpiresAtUtc = null;

        IsRestricted = true;
        FeatureGate = FeatureGate.ReadOnly;
        LicenseInformation = "License: Not activated (Free trial ended)";
        BannerText = "Free Trial Ended — Read-Only Mode: Creating new projects and importing new data are disabled. Existing projects remain accessible.";
        IsBannerVisible = true;
        IsRestrictionWarningBanner = true;
        RestrictionReasonMessage = "Your 7-day free trial has ended. Activate a license to create new projects or import new data.";
        StoredLicenseStatusSummary = "Free trial ended";
    }

    private void ClearActiveLicenseTracking()
    {
        _activeLicenseId = null;
        _activeLicenseExpiryUtc = null;
        _activeActivationExpiryUtc = null;
        _activeIsDevelopment = false;
    }

    private static string FormatValidLicenseInformation(LicenseVerificationResult result, bool isDevelopment)
    {
        var expiry = result.LicenseExpiryUtc?.ToLocalTime().ToString("yyyy-MM-dd") ?? "Unknown";
        return $"License: {result.LicenseId} · Valid until {expiry}" + (isDevelopment ? " · Dev test" : string.Empty);
    }

    private void RaiseStateChanged() => StateChanged?.Invoke(this, EventArgs.Empty);
}

