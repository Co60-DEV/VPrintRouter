using System.Globalization;
using System.IO;
using VPrintRouter.Models;
using VPrintRouter.Shared;

namespace VPrintRouter.Services;

public enum UpdateCheckStatus
{
    UpToDate,
    UpdateAvailable,
    Failed,
    Busy
}

public sealed record UpdateCheckResult(
    UpdateCheckStatus Status,
    string CurrentVersion,
    UpdateRelease? Release,
    string Message);

public sealed class UpdateLaunchEventArgs : EventArgs
{
    public PreparedUpdate Update { get; }
    public bool IsRollback { get; }

    public UpdateLaunchEventArgs(PreparedUpdate update, bool isRollback)
    {
        Update = update;
        IsRollback = isRollback;
    }
}

/// <summary>Coordinates update checks, verified downloads, rollback preparation and installer
/// launch. Raises <see cref="Changed"/> whenever the state shown in the settings window changes.
/// Settings in %APPDATA%\VPrintRouter\settings.json are never modified by updates or rollbacks.</summary>
public sealed class UpdateManager
{
    public static readonly TimeSpan AutoCheckInterval = TimeSpan.FromHours(6);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly UpdateState _state;

    private UpdateRelease? _availableRelease;
    private PreparedUpdate? _preparedUpdate;
    private PreparedUpdate? _preparedRollback;
    private bool _isBusy;
    private string _statusText;
    private double? _progress;
    private bool _progressIndeterminate;
    private int _lastReportedPercent = -1;
    private string _progressPrefix = string.Empty;
    private DateTime? _lastCheckedLocal;
    private string? _rollbackVersionHint;

    public event EventHandler? Changed;

    public bool IsBusy => _isBusy;
    public string StatusText => _statusText;
    public double? Progress => _progress;
    public bool ProgressIndeterminate => _progressIndeterminate;
    public UpdateRelease? AvailableRelease => _availableRelease;
    public PreparedUpdate? PreparedUpdate => _preparedUpdate;
    public DateTime? LastCheckedLocal => _lastCheckedLocal;

    /// <summary>True when the last check recorded a release newer than the running version.
    /// Used to re-check promptly on startup even if the last check was recent.</summary>
    public bool HasKnownNewerVersion => UpdateService.IsNewer(_state.LastSeenVersion, CurrentVersion);

    public string CurrentVersion => UpdateService.NormalizeVersion(ProductInfo.Version);

    /// <summary>Version offered by the rollback button when known (otherwise null).</summary>
    public string? RollbackVersionHint => _rollbackVersionHint;

    public string RollbackButtonText => _rollbackVersionHint != null
        ? $"Откатить до версии {_rollbackVersionHint}"
        : "Откатить предыдущую версию";

    public UpdateState State => _state;

    public UpdateManager()
    {
        _state = UpdateService.LoadState();
        ProcessStartupState();
        RefreshRollbackHint();
        _statusText = BuildIdleStatus();
    }

    // ------------------------------------------------------------------ checking

    public async Task<UpdateCheckResult> CheckAsync(bool manual, CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.Busy, CurrentVersion, _availableRelease,
                "Проверка или загрузка обновления уже выполняется.");
        }

        try
        {
            if (manual)
            {
                AppLog.Info("Manual update check started.");
            }

            BeginBusy("Проверка обновлений на GitHub…", indeterminate: true);
            UpdateRelease latest;
            try
            {
                latest = await UpdateService.FetchLatestReleaseAsync(ct);
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var message = UpdateService.DescribeException(ex);
                AppLog.Warn("Update check failed: " + message);
                _lastCheckedLocal = DateTime.Now;
                _state.LastCheckedUtc = DateTime.UtcNow.ToString("O");
                UpdateService.SaveState(_state);
                _statusText = "Не удалось проверить обновления: " + message;
                return new UpdateCheckResult(UpdateCheckStatus.Failed, CurrentVersion, _availableRelease, message);
            }

            var checkedAt = DateTime.Now;
            _lastCheckedLocal = checkedAt;
            _state.LastCheckedUtc = DateTime.UtcNow.ToString("O");
            _state.LastSeenVersion = latest.Version;
            UpdateService.SaveState(_state);

            if (UpdateService.IsNewer(latest.Version, CurrentVersion))
            {
                _availableRelease = latest;
                RefreshRollbackHint();
                var note = IsAutoInstallSuppressed(latest.Version)
                    ? " Автоматическая установка этой версии отключена после отката — установите её вручную при необходимости."
                    : string.Empty;
                _statusText = $"Доступна версия {latest.Version} от {latest.PublishedText}.{note}";
                AppLog.Info(
                    $"Update check: available version {latest.Version} (current {CurrentVersion}); release '{latest.TagName}'.");
                return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, CurrentVersion, latest, _statusText);
            }

            _availableRelease = null;
            _preparedUpdate = null;
            _statusText = $"Установлена последняя версия: VPrint Router {ProductInfo.ReleaseLabel} · сборка {ProductInfo.BuildDate} (проверено в {checkedAt:HH:mm}).";
            AppLog.Info($"Update check: current version {CurrentVersion} is up to date (latest release {latest.Version}).");
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate, CurrentVersion, latest, _statusText);
        }
        finally
        {
            try
            {
                EndBusy();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // ------------------------------------------------------------------ update preparation

    public async Task<PreparedUpdate?> PrepareUpdateAsync(
        UpdateRelease release,
        bool automatic,
        CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return null;
        }

        try
        {
            if (_preparedUpdate != null &&
                UpdateService.IsSameVersion(_preparedUpdate.Version, release.Version) &&
                File.Exists(_preparedUpdate.SetupPath))
            {
                _statusText = $"Обновление {release.Version} готово к установке.";
                return _preparedUpdate;
            }

            _preparedUpdate = null;
            _availableRelease = release;

            if (!release.CanInstall)
            {
                _statusText = $"В выпуске {release.Version} не найден установщик или файл SHA256SUMS.txt.";
                AppLog.Warn("Update preparation failed: " + _statusText);
                return null;
            }

            AppLog.Info(
                $"Preparing {(automatic ? "automatic " : string.Empty)}update to {release.Version} (current {CurrentVersion}).");

            // Cache the currently installed version for rollback. This is best effort: if it
            // fails, the rollback action can still download the previous release from GitHub.
            BeginBusy($"Сохранение резервной копии версии {CurrentVersion}…", indeterminate: true);
            try
            {
                var backup = await UpdateService.EnsureBackupForVersionAsync(CurrentVersion, null, ct);
                _state.PreviousVersion = CurrentVersion;
                UpdateService.SaveState(_state);
                RefreshRollbackHint();
                AppLog.Info($"Rollback backup ready: version {backup.Version}, SHA-256 {backup.Sha256}.");
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                _state.PreviousVersion = CurrentVersion;
                UpdateService.SaveState(_state);
                AppLog.Warn(
                    $"Could not cache a rollback backup for version {CurrentVersion}: {UpdateService.DescribeException(ex)}. " +
                    "The previous release can still be downloaded from GitHub when rolling back.");
            }

            var targetPath = UpdateService.DownloadSetupPath(release.Version);
            var downloadPrefix = $"Загрузка обновления {release.Version}… ";
            BeginBusy(
                $"Загрузка обновления {release.Version}…", indeterminate: false, progress: 0, progressPrefix: downloadPrefix);
            try
            {
                var (path, sha) = await UpdateService.DownloadReleaseSetupAsync(
                    release,
                    targetPath,
                    fraction => ReportProgress(fraction, downloadPrefix),
                    ct,
                    verifying: () => BeginBusy("Проверка контрольной суммы…", indeterminate: true));
                _preparedUpdate = new PreparedUpdate(release.Version, path, sha, CurrentVersion, IsRollback: false);
                _statusText = $"Обновление {release.Version} готово к установке.";
                AppLog.Info($"Update {release.Version} downloaded and verified: '{path}', SHA-256 {sha}.");
                return _preparedUpdate;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var message = UpdateService.DescribeException(ex);
                AppLog.Warn("Update preparation failed: " + message);
                _statusText = "Не удалось подготовить обновление: " + message;
                return null;
            }
        }
        finally
        {
            try
            {
                EndBusy();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // ------------------------------------------------------------------ rollback

    public async Task<PreparedUpdate?> PrepareRollbackAsync(CancellationToken ct = default)
    {
        if (!await _gate.WaitAsync(0, ct))
        {
            return null;
        }

        try
        {
            if (_preparedRollback != null && File.Exists(_preparedRollback.SetupPath))
            {
                _statusText = $"Откат до версии {_preparedRollback.Version} готов.";
                return _preparedRollback;
            }

            _preparedRollback = null;
            var downloadPrefix = "Загрузка установщика для отката… ";
            BeginBusy("Подготовка отката на предыдущую версию…", indeterminate: true);
            try
            {
                var prepared = await UpdateService.PrepareRollbackSetupAsync(
                    CurrentVersion,
                    _state.PreviousVersion,
                    fraction => ReportProgress(fraction, downloadPrefix),
                    ct,
                    verifying: () => BeginBusy("Проверка контрольной суммы…", indeterminate: true));
                _preparedRollback = prepared;
                _statusText = $"Откат до версии {prepared.Version} готов.";
                AppLog.Info(
                    $"Rollback to {prepared.Version} prepared: '{prepared.SetupPath}', SHA-256 {prepared.Sha256}.");
                return prepared;
            }
            catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
            {
                var message = UpdateService.DescribeException(ex);
                AppLog.Warn("Rollback preparation failed: " + message);
                _statusText = "Не удалось подготовить откат: " + message;
                return null;
            }
        }
        finally
        {
            try
            {
                EndBusy();
            }
            finally
            {
                _gate.Release();
            }
        }
    }

    // ------------------------------------------------------------------ launching

    /// <summary>Launches the prepared installer elevated (/S /launch). On success the caller must
    /// exit the application so that files can be replaced and the setup restarts the new version.</summary>
    public bool TryLaunch(PreparedUpdate prepared, bool isRollback, out string error)
    {
        error = string.Empty;
        if (_isBusy)
        {
            error = "Дождитесь завершения текущей операции обновления.";
            return false;
        }

        var current = CurrentVersion;
        var snapshot = new UpdateState
        {
            PreviousVersion = _state.PreviousVersion,
            SuppressedVersion = _state.SuppressedVersion,
            PendingAction = _state.PendingAction,
            PendingFromVersion = _state.PendingFromVersion,
            PendingToVersion = _state.PendingToVersion
        };

        if (isRollback)
        {
            // Remember the version we are leaving so that automatic updates do not immediately
            // reinstall it (and older ones) after a rollback. Manual installation stays possible.
            _state.SuppressedVersion = current;
            _state.PendingAction = "rollback";
            _state.PendingFromVersion = current;
            _state.PendingToVersion = prepared.Version;
        }
        else
        {
            _state.PreviousVersion = current;
            _state.PendingAction = "update";
            _state.PendingFromVersion = current;
            _state.PendingToVersion = prepared.Version;
        }
        UpdateService.SaveState(_state);

        _statusText = isRollback
            ? $"Запуск установщика версии {prepared.Version} для отката…"
            : $"Запуск установщика обновления {prepared.Version}…";
        RaiseChanged();

        if (!UpdateService.TryLaunchInstaller(prepared.SetupPath, out var launchError))
        {
            _state.PreviousVersion = snapshot.PreviousVersion;
            _state.SuppressedVersion = snapshot.SuppressedVersion;
            _state.PendingAction = snapshot.PendingAction;
            _state.PendingFromVersion = snapshot.PendingFromVersion;
            _state.PendingToVersion = snapshot.PendingToVersion;
            UpdateService.SaveState(_state);
            _statusText = "Не удалось запустить установщик: " + launchError;
            error = launchError;
            AppLog.Warn("Installer launch failed: " + launchError);
            RefreshRollbackHint();
            RaiseChanged();
            return false;
        }

        AppLog.Info(isRollback
            ? $"Rollback installer launched: version {prepared.Version} (from {current}); setup='{prepared.SetupPath}', SHA-256 {prepared.Sha256}."
            : $"Update installer launched: version {prepared.Version} (from {current}); setup='{prepared.SetupPath}', SHA-256 {prepared.Sha256}.");
        return true;
    }

    public void ReportLaunchBlocked(string? message = null)
    {
        if (_isBusy)
        {
            return;
        }
        _statusText = string.IsNullOrWhiteSpace(message)
            ? "Обновление можно установить после завершения текущей печати или закрытия окна выбора принтера."
            : message;
        RaiseChanged();
    }

    /// <summary>True when automatic installation of the version is suppressed after a rollback.
    /// A release newer than the suppressed version is installed automatically again.</summary>
    public bool IsAutoInstallSuppressed(string? version)
    {
        var suppressed = UpdateService.ParseVersion(_state.SuppressedVersion);
        var candidate = UpdateService.ParseVersion(version);
        return suppressed != null && candidate != null && candidate.CompareTo(suppressed) <= 0;
    }

    // ------------------------------------------------------------------ state helpers

    private void ProcessStartupState()
    {
        if (string.IsNullOrEmpty(_state.PendingAction) || string.IsNullOrEmpty(_state.PendingToVersion))
        {
            return;
        }

        var action = _state.PendingAction;
        var from = UpdateService.NormalizeVersion(_state.PendingFromVersion);
        var to = UpdateService.NormalizeVersion(_state.PendingToVersion);
        var current = CurrentVersion;
        if (UpdateService.IsSameVersion(current, to))
        {
            if (string.Equals(action, "update", StringComparison.OrdinalIgnoreCase))
            {
                if (from.Length > 0)
                {
                    _state.PreviousVersion = from;
                }
                AppLog.Info($"Update completed: version {from} -> {current}.");
            }
            else if (string.Equals(action, "rollback", StringComparison.OrdinalIgnoreCase))
            {
                if (from.Length > 0)
                {
                    _state.SuppressedVersion = from;
                }
                _state.PreviousVersion = null;
                AppLog.Info($"Rollback completed: version {from} -> {current}.");
            }
        }
        else
        {
            AppLog.Warn($"Pending {action} to version {to} did not finish; running version is {current}.");
        }

        _state.PendingAction = null;
        _state.PendingFromVersion = null;
        _state.PendingToVersion = null;
        UpdateService.SaveState(_state);
    }

    private void RefreshRollbackHint()
    {
        var current = CurrentVersion;
        var hint = UpdateService.NormalizeVersion(_state.PreviousVersion);
        if (hint.Length > 0 && UpdateService.IsNewer(current, hint))
        {
            _rollbackVersionHint = hint;
            return;
        }

        _rollbackVersionHint = UpdateService.GetCachedBackupVersions()
            .FirstOrDefault(version => UpdateService.IsNewer(current, version));
    }

    private string BuildIdleStatus()
    {
        if (TryParseUtc(_state.LastCheckedUtc, out var utc))
        {
            _lastCheckedLocal = utc.ToLocalTime();
            var checkedAt = _lastCheckedLocal.Value.ToString("dd.MM.yyyy HH:mm");
            if (!UpdateService.IsNewer(_state.LastSeenVersion, CurrentVersion))
            {
                return $"Установлена последняя версия: VPrint Router {ProductInfo.ReleaseLabel} · сборка {ProductInfo.BuildDate} (проверено {checkedAt}).";
            }
            return $"Последняя проверка обновлений: {checkedAt}.";
        }
        return "Проверка обновлений ещё не выполнялась.";
    }

    private static bool TryParseUtc(string? text, out DateTime utc)
    {
        utc = default;
        return !string.IsNullOrWhiteSpace(text) &&
               DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out utc) &&
               utc.Kind != DateTimeKind.Unspecified;
    }

    // ------------------------------------------------------------------ busy/progress

    private void BeginBusy(string status, bool indeterminate, double? progress = null, string? progressPrefix = null)
    {
        _isBusy = true;
        _statusText = status;
        _progressIndeterminate = indeterminate;
        _progress = progress;
        if (!indeterminate && progressPrefix != null)
        {
            _progressPrefix = progressPrefix;
        }
        _lastReportedPercent = -1;
        RaiseChanged();
    }

    private void EndBusy()
    {
        _isBusy = false;
        _progress = null;
        _progressIndeterminate = false;
        _lastReportedPercent = -1;
        RaiseChanged();
    }

    private void ReportProgress(double fraction, string prefix)
    {
        var percent = (int)Math.Round(Math.Clamp(fraction, 0.0, 1.0) * 100.0);
        if (_progressPrefix == prefix && _progress is not null && percent == _lastReportedPercent &&
            !_progressIndeterminate)
        {
            return;
        }

        _progressPrefix = prefix;
        _lastReportedPercent = percent;
        _isBusy = true;
        _progressIndeterminate = false;
        _progress = percent;
        _statusText = $"{prefix}{percent}%";
        RaiseChanged();
    }

    private void RaiseChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
