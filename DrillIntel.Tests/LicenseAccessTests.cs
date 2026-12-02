using System;
using System.IO;
using System.Threading.Tasks;
using DrillIntel.Data;
using DrillIntel.Licensing.Client;
using DrillIntel.Licensing.Core.Verification;
using DrillIntel.Projects;
using DrillIntel.Services;
using DrillIntel.ViewModels;
using Xunit;

namespace DrillIntel.Tests;

public class LicenseAccessTests
{
    private sealed class StubProjectService : IProjectService
    {
        public int CreateCalls { get; private set; }
        public int OpenCalls { get; private set; }
        public bool CreateNewProject() { CreateCalls++; return false; }
        public Task<bool> CreateNewProjectAsync() { CreateCalls++; return Task.FromResult(false); }
        public bool OpenProject() { OpenCalls++; return false; }
        public bool OpenProject(string filePath) { OpenCalls++; return false; }
    }

    private sealed class StubRecentProjectsService : IRecentProjectsService
    {
        public event EventHandler? RecentProjectsChanged;
        public System.Collections.Generic.IReadOnlyList<DrillIntel.Models.RecentProject> GetRecentProjects() => Array.Empty<DrillIntel.Models.RecentProject>();
        public void AddOrUpdate(string filePath, string? wellName = null, string? fieldName = null) => RecentProjectsChanged?.Invoke(this, EventArgs.Empty);
        public void TogglePin(string filePath) { }
        public void Remove(string filePath) { }
        public void Clear() { }
    }

    [Fact]
    public async Task ExpiredProductionLicense_EnforcesOptionB_AndDoesNotSayNotActivated()
    {
        var now = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        var expiry = now.AddDays(-2);
        var service = new LicenseAccessService(
            utcNow: () => now,
            isDebugBuild: false,
            startOrContinueTrial: _ => new FreeTrialStatus(IsExpired: false, DaysRemaining: 5, ExpiresAtUtc: now.AddDays(5)),
            hasProductionPackage: () => true,
            hasDevelopmentBundle: () => false,
            verifyProductionAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(new LicenseVerificationResult(
                IsValid: false,
                FailureReason: "The license term has expired.",
                LicenseId: "LIC-EXP-001",
                AcceptedRevision: 1,
                EffectiveUtc: null,
                StateWasPersisted: false,
                Plan: "30-day",
                LicenseExpiryUtc: expiry,
                ActivationExpiryUtc: now.AddDays(10),
                FailureKind: LicenseFailureKind.LicenseExpired)),
            verifyDevelopmentAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null));

        service.Initialize();
        await service.RefreshAsync();

        Assert.True(service.IsRestricted);
        Assert.False(service.CanCreateProject);
        Assert.False(service.CanImportData);
        Assert.True(service.IsBannerVisible);
        Assert.True(service.IsRestrictionWarningBanner);
        Assert.Contains("LIC-EXP-001", service.LicenseInformation);
        Assert.Contains("Expired", service.LicenseInformation, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Not activated", service.LicenseInformation, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Read-Only Mode", service.BannerText, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ExpiredPackagesInDebug_KeepLicenseDeactivatedAndUnrestricted()
    {
        var now = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        var expiry = now.AddHours(-1);
        var service = new LicenseAccessService(
            utcNow: () => now,
            isDebugBuild: true,
            startOrContinueTrial: _ => throw new InvalidOperationException("Trial should not run in Debug"),
            hasProductionPackage: () => true,
            hasDevelopmentBundle: () => true,
            verifyProductionAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(new LicenseVerificationResult(
                IsValid: false,
                FailureReason: "The license term has expired.",
                LicenseId: "LIC-PROD-EXP",
                AcceptedRevision: 1,
                EffectiveUtc: null,
                StateWasPersisted: false,
                Plan: "30-day",
                LicenseExpiryUtc: expiry,
                ActivationExpiryUtc: now.AddDays(5),
                FailureKind: LicenseFailureKind.LicenseExpired)),
            verifyDevelopmentAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(new LicenseVerificationResult(
                IsValid: false,
                FailureReason: "The license term has expired.",
                LicenseId: "LIC-DEV-001",
                AcceptedRevision: 1,
                EffectiveUtc: null,
                StateWasPersisted: false,
                Plan: "1-day",
                LicenseExpiryUtc: expiry,
                ActivationExpiryUtc: now.AddDays(5),
                FailureKind: LicenseFailureKind.LicenseExpired)));

        service.Initialize();
        await service.RefreshAsync();
        service.EvaluateRuntimeExpiration();

        Assert.False(service.IsRestricted);
        Assert.True(service.CanCreateProject);
        Assert.True(service.CanImportData);
        Assert.False(service.IsBannerVisible);
        Assert.False(service.IsRestrictionWarningBanner);
        Assert.Equal("License: Deactivated (Debug mode)", service.LicenseInformation);
    }

    [Fact]
    public async Task SevenDayTrialEnded_EnforcesOptionB_ReadOnlyMode()
    {
        var now = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        var service = new LicenseAccessService(
            utcNow: () => now,
            isDebugBuild: false,
            startOrContinueTrial: _ => new FreeTrialStatus(IsExpired: true, DaysRemaining: 0, ExpiresAtUtc: now.AddDays(-1)),
            hasProductionPackage: () => false,
            hasDevelopmentBundle: () => false,
            verifyProductionAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null),
            verifyDevelopmentAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null));

        service.Initialize();
        await service.RefreshAsync();

        Assert.True(service.IsRestricted);
        Assert.False(service.CanCreateProject);
        Assert.False(service.CanImportData);
        Assert.True(service.IsBannerVisible);
        Assert.True(service.IsRestrictionWarningBanner);
        Assert.Contains("Free Trial Ended", service.BannerText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Read-Only Mode", service.BannerText, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Free trial ended", service.LicenseInformation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ActiveLicense_ExpiresAtRuntime_RestrictsSessionAndReActivationUnlocks()
    {
        var currentNow = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        var expiry = currentNow.AddMinutes(30);
        var service = new LicenseAccessService(
            utcNow: () => currentNow,
            isDebugBuild: false,
            startOrContinueTrial: _ => new FreeTrialStatus(IsExpired: true, DaysRemaining: 0, ExpiresAtUtc: currentNow.AddDays(-10)),
            hasProductionPackage: () => true,
            hasDevelopmentBundle: () => false,
            verifyProductionAsync: (t, _) => Task.FromResult<LicenseVerificationResult?>(new LicenseVerificationResult(
                IsValid: t < expiry,
                FailureReason: t < expiry ? null : "The license term has expired.",
                LicenseId: "LIC-RT-001",
                AcceptedRevision: 1,
                EffectiveUtc: t < expiry ? t : null,
                StateWasPersisted: true,
                Plan: "30-day",
                LicenseExpiryUtc: expiry,
                ActivationExpiryUtc: currentNow.AddDays(30),
                FailureKind: t < expiry ? LicenseFailureKind.None : LicenseFailureKind.LicenseExpired)),
            verifyDevelopmentAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null));

        service.Initialize();
        await service.RefreshAsync();

        Assert.False(service.IsRestricted);
        Assert.True(service.CanCreateProject);
        Assert.True(service.CanImportData);

        // Advance clock past expiry while app stays open
        currentNow = expiry.AddSeconds(1);
        service.EvaluateRuntimeExpiration();

        Assert.True(service.IsRestricted);
        Assert.False(service.CanCreateProject);
        Assert.False(service.CanImportData);
        Assert.Contains("Expired", service.LicenseInformation, StringComparison.OrdinalIgnoreCase);

        // Renew license
        var renewedResult = new LicenseVerificationResult(
            IsValid: true,
            FailureReason: null,
            LicenseId: "LIC-RT-001",
            AcceptedRevision: 2,
            EffectiveUtc: currentNow,
            StateWasPersisted: true,
            Plan: "6-month",
            LicenseExpiryUtc: currentNow.AddDays(180),
            ActivationExpiryUtc: currentNow.AddDays(90),
            FailureKind: LicenseFailureKind.None);

        service.ApplyVerifiedLicense(renewedResult, isDevelopment: false);

        Assert.False(service.IsRestricted);
        Assert.True(service.CanCreateProject);
        Assert.True(service.CanImportData);
        Assert.False(service.IsBannerVisible);
        Assert.Contains("Valid until", service.LicenseInformation, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task MainViewModel_And_NoProjectViewModel_DisableNewProjectAndImports_WhileKeepingOpenProjectEnabled()
    {
        var now = DateTimeOffset.Parse("2026-11-30T10:00:00Z");
        var licenseService = new LicenseAccessService(
            utcNow: () => now,
            isDebugBuild: false,
            startOrContinueTrial: _ => new FreeTrialStatus(IsExpired: true, DaysRemaining: 0, ExpiresAtUtc: now.AddDays(-1)),
            hasProductionPackage: () => false,
            hasDevelopmentBundle: () => false,
            verifyProductionAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null),
            verifyDevelopmentAsync: (_, _) => Task.FromResult<LicenseVerificationResult?>(null));

        using var session = new ProjectSession();
        var projectService = new StubProjectService();
        var recentService = new StubRecentProjectsService();

        var mainVm = new MainViewModel(session, projectService, recentService, null, licenseService);
        var noProjectVm = new NoProjectViewModel(session, projectService, recentService, licenseService);

        // Wait briefly for constructor RefreshAsync
        await licenseService.RefreshAsync();

        Assert.True(mainVm.IsLicenseRestricted);
        Assert.False(mainVm.NewProjectCommand.CanExecute(null));
        Assert.False(noProjectVm.NewProjectCommand.CanExecute(null));
        Assert.True(mainVm.LoadProjectCommand.CanExecute(null));
        Assert.True(noProjectVm.LoadProjectCommand.CanExecute(null));

        // Even when an existing project is loaded, imports stay blocked in Option B
        string tempDb = Path.Combine(Path.GetTempPath(), $"drillintel_lic_test_{Guid.NewGuid():N}.dintel");
        try
        {
            SchemaInitializer.CreateDatabase(tempDb);
            session.Load(tempDb);

            Assert.True(mainVm.IsProjectOpen);
            Assert.False(mainVm.CanImportData);
            Assert.False(mainVm.CanImportProjectData);
            Assert.False(mainVm.NavigateToImportTimelogCommand.CanExecute(null));
            Assert.False(mainVm.NavigateToImportDepthlogCommand.CanExecute(null));

            var planVm = new BroomstickPlanManageViewModel(null, licenseAccessService: licenseService);
            Assert.False(planVm.CanImportPlan);
            Assert.False(planVm.OpenImportDialogCommand.CanExecute(null));
        }
        finally
        {
            session.Close();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (File.Exists(tempDb))
                File.Delete(tempDb);
        }
    }
}

