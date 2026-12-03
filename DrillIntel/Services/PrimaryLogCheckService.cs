using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using DrillIntel.Data;
using DrillIntel.Data.Objects.DataObjects.Models;
using DrillIntel.Projects;
using DrillIntel.ViewModels;

namespace DrillIntel.Services;

public enum PrimaryLogPromptAction
{
    Proceed,
    OpenEditors,
    Cancel
}

public sealed record PrimaryLogMissingStatus(
    bool MissingPrimaryTimeLog,
    bool MissingPrimaryDepthLog,
    TimeLog? FirstTimeLog,
    DepthLog? FirstDepthLog)
{
    public bool HasMissingPrimaryLog => MissingPrimaryTimeLog || MissingPrimaryDepthLog;

    public string BuildSummaryMessage()
    {
        if (MissingPrimaryTimeLog && MissingPrimaryDepthLog)
            return "Neither a Primary TimeLog nor a Primary DepthLog is set in this project.";
        if (MissingPrimaryTimeLog)
            return "No Primary TimeLog is set in this project.";
        if (MissingPrimaryDepthLog)
            return "No Primary DepthLog is set in this project.";
        return string.Empty;
    }
}

/// <summary>
/// Checks whether a project has TimeLogs/DepthLogs without a PrimaryLog designation
/// and prompts the user when opening a project or running charts/programs.
/// </summary>
public static class PrimaryLogCheckService
{
    public static async Task<PrimaryLogMissingStatus> InspectAsync(ProjectSession session)
    {
        if (session == null || !session.IsProjectOpen)
            return new PrimaryLogMissingStatus(false, false, null, null);

        var repo = new WellDataRepository(session);
        var timeLogs = await repo.GetTimeLogsAsync();
        var depthLogs = await repo.GetDepthLogsAsync();

        bool missingTime = timeLogs.Count > 0 && !timeLogs.Any(t => t.PrimaryLog);
        bool missingDepth = depthLogs.Count > 0 && !depthLogs.Any(d => d.PrimaryLog);

        return new PrimaryLogMissingStatus(
            missingTime,
            missingDepth,
            timeLogs.FirstOrDefault(),
            depthLogs.FirstOrDefault());
    }

    public static async Task<bool> PromptIfMissingAsync(
        ProjectSession session,
        bool isProjectOpenTrigger,
        Func<PrimaryLogMissingStatus, bool, PrimaryLogPromptAction>? promptHandler = null,
        Func<TimeLog, Task<bool>>? openTimeLogEditor = null,
        Func<DepthLog, Task<bool>>? openDepthLogEditor = null)
    {
        if (session == null || !session.IsProjectOpen)
            return false;

        var status = await InspectAsync(session);
        if (!status.HasMissingPrimaryLog)
            return true;

        // Avoid blocking headless unit tests that do not attach a prompt handler or WPF Application.
        if (promptHandler == null && Application.Current == null)
            return true;

        var action = promptHandler != null
            ? promptHandler(status, isProjectOpenTrigger)
            : ShowDefaultPrompt(status, isProjectOpenTrigger);

        if (action == PrimaryLogPromptAction.Proceed)
            return true;

        if (action == PrimaryLogPromptAction.Cancel)
            return false;

        // OpenEditors: let the user edit the missing primary log(s)
        bool editedAny = false;
        if (status.MissingPrimaryTimeLog && status.FirstTimeLog != null)
        {
            var timeEditor = openTimeLogEditor ?? (log => ShowDefaultTimeLogEditorAsync(session, log));
            if (await timeEditor(status.FirstTimeLog))
                editedAny = true;
        }

        if (status.MissingPrimaryDepthLog && status.FirstDepthLog != null)
        {
            var depthEditor = openDepthLogEditor ?? (log => ShowDefaultDepthLogEditorAsync(session, log));
            if (await depthEditor(status.FirstDepthLog))
                editedAny = true;
        }

        if (isProjectOpenTrigger)
            return true;

        if (!editedAny)
            return false;

        var updatedStatus = await InspectAsync(session);
        return !updatedStatus.HasMissingPrimaryLog;
    }

    private static PrimaryLogPromptAction ShowDefaultPrompt(PrimaryLogMissingStatus status, bool isProjectOpenTrigger)
    {
        string summary = status.BuildSummaryMessage();
        if (isProjectOpenTrigger)
        {
            var result = MessageBox.Show(
                $"{summary}\n\nCharts, summaries, and processing programs require a Primary Log. Would you like to open the Log Editor to set a Primary Log now?",
                "Primary Log Not Set",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            return result == MessageBoxResult.Yes
                ? PrimaryLogPromptAction.OpenEditors
                : PrimaryLogPromptAction.Proceed;
        }
        else
        {
            var result = MessageBox.Show(
                $"{summary}\n\nWould you like to open the Log Editor to set a Primary Log before continuing?\n\n• Yes — Open Log Editor\n• No — Continue anyway\n• Cancel — Abort",
                "Primary Log Not Set",
                MessageBoxButton.YesNoCancel,
                MessageBoxImage.Warning);

            return result switch
            {
                MessageBoxResult.Yes => PrimaryLogPromptAction.OpenEditors,
                MessageBoxResult.No => PrimaryLogPromptAction.Proceed,
                _ => PrimaryLogPromptAction.Cancel
            };
        }
    }

    public static async Task<bool> ShowDefaultTimeLogEditorAsync(ProjectSession session, TimeLog timeLog)
    {
        if (Application.Current == null || session == null || !session.IsProjectOpen || timeLog == null)
            return false;

        var repo = new WellDataRepository(session);
        var vm = new EditTimeLogViewModel(session, repo, timeLog.ObjectID, timeLog);
        await vm.InitializeAsync();

        var window = new Views.EditTimeLogWindow
        {
            DataContext = vm,
            Owner = Application.Current.MainWindow
        };

        bool? result = window.ShowDialog();
        if (result == true)
        {
            session.NotifyDataChanged();
            return true;
        }

        return false;
    }

    public static async Task<bool> ShowDefaultDepthLogEditorAsync(ProjectSession session, DepthLog depthLog)
    {
        if (Application.Current == null || session == null || !session.IsProjectOpen || depthLog == null)
            return false;

        var repo = new WellDataRepository(session);
        var vm = new EditDepthLogViewModel(session, repo, depthLog.ObjectID, depthLog);
        await vm.InitializeAsync();

        var window = new Views.EditDepthLogWindow
        {
            DataContext = vm,
            Owner = Application.Current.MainWindow
        };

        bool? result = window.ShowDialog();
        if (result == true)
        {
            session.NotifyDataChanged();
            return true;
        }

        return false;
    }
}

