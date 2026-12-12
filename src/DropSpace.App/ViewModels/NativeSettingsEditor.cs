using System.ComponentModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using DropSpace.App.Services;
using DropSpace.Core.Abstractions;
using DropSpace.Core.Models;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.ViewModels;

/// <summary>Serializes edits against the latest settings and uses the existing transactional store.</summary>
public sealed class NativeSettingsEditor : ObservableObject, IAsyncDisposable
{
    private readonly MainViewModel _main;
    private readonly IAppStringLocalizer _strings;
    private readonly ILogger<NativeSettingsEditor> _logger;
    private readonly NativeFolderPickerService _folders;
    private readonly Services.Notifications.WindowsNotificationActivityService _notifications;
    private readonly SemaphoreSlim _save = new(1, 1);
    private readonly CancellationTokenSource _stop = new();
    private AppUiMessage _error = AppUiMessage.Empty;
    private readonly EditDelay _downloadDelay;
    private readonly EditDelay _editDelay;
    private bool _retiring;
    private Task? _disposal;
    private Task _downloadSave = Task.CompletedTask;
    private (int? Connections, long? Rate, int? ConcurrentDownloads, bool? Automatic)? _pendingLimits;
    private int _savingDownloadLimits;
    public bool HasPendingDownloadLimits => _pendingLimits is not null || _savingDownloadLimits > 0;
    public DropSpace.Infrastructure.Downloads.DownloadManager Downloads { get; }
    public IRecentItemsService Recent { get; }
    public Lazy<DropSpace.Core.Agent.IAppAgentHost> Agents { get; }
    public Services.Agent.AgentSkillPackageService AgentSkill { get; }
    public NativeSettingsEditor(MainViewModel main, IAppStringLocalizer strings, ILogger<NativeSettingsEditor> logger, NativeFolderPickerService folders, Services.Notifications.WindowsNotificationActivityService notifications, DropSpace.Infrastructure.Downloads.DownloadManager downloads, IRecentItemsService recent,
        Lazy<DropSpace.Core.Agent.IAppAgentHost> agents, Services.Agent.AgentSkillPackageService agentSkill)
    {
        _main = main; _strings = strings; _logger = logger; _folders = folders; _notifications = notifications;
        Downloads = downloads; Recent = recent; Agents = agents; AgentSkill = agentSkill;
        _downloadDelay = new(400, FlushDownloadLimitsAsync);
        _editDelay = new(350, FlushEditsAsync);
        main.PropertyChanged += OnChanged;
    }
    public Task<string?> PickDownloadFolderAsync(nint windowHandle) => _folders.PickAsync(windowHandle);
    public void OpenDownloadFolder(string directory) => NativeFolderPickerService.OpenDirectory(directory);
    public string DefaultDownloadDirectory => string.IsNullOrEmpty(Settings.DefaultDownloadDirectory) ? NativeFolderPickerService.GetDownloadsDirectory() : Settings.DefaultDownloadDirectory;
    public void QueueDownloadLimits(int? connections, long? rate, int? concurrentDownloads, bool? automatic = null)
    {
        if (_retiring) return;
        var pending = _pendingLimits;
        _pendingLimits = (connections ?? pending?.Connections, rate ?? pending?.Rate,
            concurrentDownloads ?? pending?.ConcurrentDownloads, automatic ?? pending?.Automatic);
        _downloadDelay.Schedule();
    }

    public Task FlushDownloadLimitsAsync()
    {
        _downloadDelay.Cancel();
        if (_pendingLimits is not { } limits) return _downloadSave;
        _pendingLimits = null;
        return _downloadSave = SaveDownloadLimitsAsync(limits);
    }

    private async Task SaveDownloadLimitsAsync((int? Connections, long? Rate, int? ConcurrentDownloads, bool? Automatic) limits)
    {
        ++_savingDownloadLimits;
        try
        {
            await CommitAsync(settings => settings with
            {
                AutomaticDownloadConnections = limits.Automatic ?? settings.AutomaticDownloadConnections,
                MaxDownloadConnections = limits.Connections ?? settings.MaxDownloadConnections,
                DownloadSpeedLimitBytesPerSecond = limits.Rate ?? settings.DownloadSpeedLimitBytesPerSecond,
                MaxConcurrentDownloads = limits.ConcurrentDownloads ?? settings.MaxConcurrentDownloads
            });
        }
        finally { --_savingDownloadLimits; OnPropertyChanged(nameof(Settings)); }
    }
    private readonly Dictionary<string, Func<AppSettings, AppSettings>> _pendingEdits = [];
    private readonly Dictionary<string, int> _savingEdits = [];
    private Task _editSave = Task.CompletedTask;
    public bool HasPendingEdit(string key) => _pendingEdits.ContainsKey(key) || _savingEdits.ContainsKey(key);
    public void QueueEdit(string key, Func<AppSettings, AppSettings> change)
    {
        if (_retiring) return;
        _pendingEdits[key] = change;
        _editDelay.Schedule();
    }

    public Task FlushEditsAsync()
    {
        _editDelay.Cancel();
        if (_pendingEdits.Count == 0) return _editSave;
        var edits = _pendingEdits.ToArray();
        _pendingEdits.Clear();
        return _editSave = SaveEditsAsync(edits);
    }

    private async Task SaveEditsAsync(KeyValuePair<string, Func<AppSettings, AppSettings>>[] edits)
    {
        foreach (var (key, _) in edits) _savingEdits[key] = _savingEdits.GetValueOrDefault(key) + 1;
        try
        {
            await CommitAsync(settings =>
            {
                foreach (var edit in edits) settings = edit.Value(settings);
                return settings;
            });
        }
        finally
        {
            foreach (var (key, _) in edits)
            {
                if (_savingEdits[key] > 1) --_savingEdits[key]; else _savingEdits.Remove(key);
            }
            // A settings transaction can notify while its predecessor is still
            // saving. Refresh once ownership retires, including a real failure
            // rollback, but keep newer queued or in-flight values protected.
            OnPropertyChanged(nameof(Settings));
        }
    }
    public AppSettings Settings => _main.Settings;
    public string Error => _error.Render(_strings);
    private AppUiMessage ErrorMessage { set => SetProperty(ref _error, value, nameof(Error)); }
    public async Task<bool> CheckNotificationAccessAsync(bool enabled)
    {
        if (!enabled) return true;
        try
        {
            var access = await _notifications.RequestAccessAsync(_stop.Token);
            if (access == DropSpace.Core.SystemActivities.NotificationAccessState.Allowed) return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception exception) { _logger.LogWarning("Notification permission failed ({Category}).", exception.GetType().Name); }
        ErrorMessage = AppUiMessage.Resource("NotificationAccessUnavailable");
        return false;
    }
    public Task<bool> UpdateAsync(Func<AppSettings, AppSettings> change) =>
        _retiring ? Task.FromResult(false) : CommitAsync(change);

    private async Task<bool> CommitAsync(Func<AppSettings, AppSettings> change)
    {
        var entered = false;
        try
        {
            await _save.WaitAsync(_stop.Token); entered = true;
            ErrorMessage = AppUiMessage.Empty;
            await _main.UpdateSettingsAsync(change(Settings), _stop.Token);
            return true;
        }
        catch (OperationCanceledException) when (_stop.IsCancellationRequested) { return false; }
        catch (Exception exception)
        {
            _logger.LogWarning("Settings edit failed ({Category}).", exception.GetType().Name);
            ErrorMessage = AppUiMessage.Resource("NativeSettingsSaveFailed");
            OnPropertyChanged(nameof(Settings)); return false;
        }
        finally { if (entered) _save.Release(); }
    }
    public async Task PickLyricsFolderAsync(nint windowHandle)
    {
        try
        {
            if (await _folders.PickAsync(windowHandle) is { } path)
                await UpdateAsync(settings => settings with { Lyrics = settings.Lyrics with { LocalLrcDirectory = path } });
        }
        catch (Exception exception)
        { _logger.LogWarning("Lyrics folder picker failed ({Category}).", exception.GetType().Name); ErrorMessage = AppUiMessage.Resource("NativeSettingsSaveFailed"); }
    }
    private void OnChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName == nameof(MainViewModel.Settings)) OnPropertyChanged(nameof(Settings));
        if (args.PropertyName == nameof(MainViewModel.Language)) OnPropertyChanged(nameof(Error));
    }
    public ValueTask DisposeAsync() => new(_disposal ??= RetireAsync());

    private async Task RetireAsync()
    {
        _retiring = true;
        // Include immediate pointer/toggle flushes as well as timer saves.
        // A direct update already queued on the gate must finish before its
        // token is cancelled and before the window tears down its dispatcher.
        await Task.WhenAll(FlushEditsAsync(), FlushDownloadLimitsAsync());
        await _save.WaitAsync();
        try
        {
            _main.PropertyChanged -= OnChanged;
            _stop.Cancel();
        }
        finally { _save.Release(); }
    }

    // The editor and its controls share the UI context. One trailing delay per
    // burst moves its deadline without allocating a timer per pointer event.
    private sealed class EditDelay(int milliseconds, Func<Task> flush)
    {
        private long _changed;
        private CancellationTokenSource? _waiting;

        public void Schedule()
        {
            _changed = Stopwatch.GetTimestamp();
            if (_waiting is not null) return;
            _waiting = new();
            _ = WaitAsync(_waiting);
        }

        public void Cancel()
        {
            var waiting = _waiting;
            _waiting = null;
            waiting?.Cancel();
        }

        private async Task WaitAsync(CancellationTokenSource waiting)
        {
            using (waiting)
            {
                var remaining = milliseconds;
                while (remaining > 0)
                {
                    await Task.Delay(remaining, waiting.Token).ConfigureAwait(
                        ConfigureAwaitOptions.ContinueOnCapturedContext | ConfigureAwaitOptions.SuppressThrowing);
                    if (waiting.IsCancellationRequested) return;
                    remaining = milliseconds - (int)Stopwatch.GetElapsedTime(_changed).TotalMilliseconds;
                }
                _waiting = null;
                await flush();
            }
        }
    }
}
