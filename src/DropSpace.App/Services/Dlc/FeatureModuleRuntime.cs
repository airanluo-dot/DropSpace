using System.Text.Json;
using DropSpace.Core.Dlc;
using DropSpace.Infrastructure.Dlc;
using Microsoft.Extensions.Logging;

namespace DropSpace.App.Services.Dlc;

/// <summary>Application-owned feature lifecycle. Package IO, worker IPC and UI rendering have separate owners.</summary>
public sealed class FeatureModuleRuntime(ModulePackageStore store, OfficialModuleCatalog catalog,
    ILogger<FeatureModuleRuntime> logger) : IAsyncDisposable
{
    private sealed class Slot(ModuleInstallation installation)
    {
        public ModuleInstallation Installation = installation;
        public ModuleManifest? Manifest;
        public ModuleManifest? PendingManifest;
        public bool Removing;
        public ModuleWorkerClient? Worker;
        public ModuleRunState State;
        public long Generation;
        public CancellationTokenSource Requests = new();
        public SemaphoreSlim Gate = new(1, 1);
        public ModuleIslandContent? Island;
        public Dictionary<CancellationTokenSource, int> Calls = [];
        public HashSet<CancellationTokenSource> Canceling = [];
    }
    private readonly object _sync = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);
    private readonly HashSet<string> _startupRetirements = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _lifetime = new();
    private Timer? _expiry;
    private Task? _initialization, _disposal;
    private bool _disposed;
    public event EventHandler? Changed;
    internal (int WorkerOwners, int AliveWorkers, int ActiveCalls, bool HasExpiryTimer, bool Disposed) DiagnosticState
    {
        get { lock (_sync) return (_slots.Values.Count(s => s.Worker is not null),
            _slots.Values.Count(s => s.Worker?.IsAlive == true), _slots.Values.Sum(s => s.Calls.Values.Sum()), _expiry is not null, _disposed); }
    }
    // OfficialModuleCatalog rejects duplicate IDs and atomically replaces a
    // read-only list after validating the entire refresh.
    public IReadOnlyList<OfficialModulePackage> AvailablePackages => catalog.Packages;
    public OfficialModulePackage? GetPackage(string id) => GetPackage(AvailablePackages, id);
    private static OfficialModulePackage? GetPackage(IReadOnlyList<OfficialModulePackage> packages, string id)
    {
        for (var i = 0; i < packages.Count; i++)
            if (packages[i].Id == id) return packages[i];
        return null;
    }

    // Only the isolated UI fixture has a catalog containing the sample. A
    // legacy installation in the regular profile must remain removable, but
    // neither startup nor a command from the agent may reactivate it.
    internal bool IsRetirementOnly(string id) =>
        id == "dropspace.sample" && GetPackage(id) is null;
    public async Task RefreshCatalogAsync(CancellationToken token)
    {
        await catalog.RefreshAsync(token).ConfigureAwait(false);
        Notify();
    }
    public IReadOnlyList<ModuleSnapshot> Snapshots
    {
        get
        {
            lock (_sync)
            {
                var packages = AvailablePackages;
                if (packages.Count == 0 && _slots.Count == 0) return [];
                var result = new List<ModuleSnapshot>(Math.Max(packages.Count, _slots.Count));
                var matched = 0;
                foreach (var package in packages)
                {
                    if (_slots.TryGetValue(package.Id, out var slot))
                    {
                        result.Add(new(slot.Installation, slot.State, slot.Manifest));
                        matched++;
                    }
                    else result.Add(new(new(package.Id, null, false, 0), ModuleRunState.Stopped, null));
                }
                // A withdrawn installation must still be visible for removal.
                if (matched < _slots.Count)
                    foreach (var (id, slot) in _slots)
                        if (GetPackage(packages, id) is null)
                            result.Add(new(slot.Installation, slot.State, slot.Manifest));
                return result;
            }
        }
    }

    internal bool IsActive(ModuleManifest manifest)
    {
        lock (_sync) return !_disposed && _slots.TryGetValue(manifest.Id, out var slot) &&
            slot.Installation.Enabled && slot.State == ModuleRunState.Running && ReferenceEquals(slot.Manifest, manifest);
    }

    private IReadOnlyList<(string Id, ModuleManifest Manifest, ModuleIslandContent Content)>? _islandSnapshot;
    private DateTimeOffset _nextExpiry;
    public IReadOnlyList<(string Id, ModuleManifest Manifest, ModuleIslandContent Content)> IslandContents
    {
        get
        {
            lock (_sync)
            {
                // Empty resident Islands never need a list, a timer or a clock read.
                if (_expiry is null || _disposed) return [];
                var now = DateTimeOffset.UtcNow;
                if (_islandSnapshot is not null && now < _nextExpiry) return _islandSnapshot;
                var result = new List<(string, ModuleManifest, ModuleIslandContent)>();
                foreach (var (id, slot) in _slots)
                    if (slot is { State: ModuleRunState.Running, Installation.Enabled: true, Manifest: { } manifest, Island: { } island }
                        && island.ExpiresAt > now) result.Add((id, manifest, island));
                return _islandSnapshot = result.AsReadOnly();
            }
        }
    }
    private void Notify()
    {
        foreach (var handler in Delegate.EnumerateInvocationList(Changed))
            try { handler(this, EventArgs.Empty); }
            catch (Exception error) when (error is not OutOfMemoryException) { logger.LogWarning("Module UI subscriber failed: {Category}", error.GetType().Name); }
    }
    private Slot GetSlot(string id)
    {
        if (!ModuleContract.ValidId(id)) throw new InvalidDataException("ModuleNotOfficial");
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!_slots.TryGetValue(id, out var slot))
            {
                if (GetPackage(id) is null) throw new InvalidDataException("ModuleNotOfficial");
                _slots.Add(id, slot = new(new(id, null, false, 0)));
            }
            return slot;
        }
    }
    public Task InitializeAsync()
    {
        lock (_sync) return _initialization ??= Task.Run(async () =>
        {
            try { await InitializeCoreAsync().ConfigureAwait(false); }
            finally { lock (_sync) _startupRetirements.Clear(); }
        });
    }
    private async Task InitializeCoreAsync()
    {
        // Missing Modules state is a read-only fast path: no directory, timer or empty process.
        var entries = await store.LoadAsync(_lifetime.Token).ConfigureAwait(false);
        Slot[] slots;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            slots = entries.Select(entry => new Slot(entry)).ToArray();
            foreach (var slot in slots) _slots[slot.Installation.Id] = slot;
        }
        if (slots.Length == 0)
        {
            Notify();
            return;
        }
        // Recover every journal and verify every committed package before resolving
        // dependencies. Directory enumeration order is not a dependency order, and a
        // journal alone cannot prove that a dependency's package is still available.
        foreach (var slot in slots)
        {
            // A damaged journal with no readable backup carries no reliable
            // data version. Do not overwrite it with a staging-cleanup receipt.
            if (HasUnknownDataFormat(slot.Installation)) continue;
            try { await RunAsync(slot, async () =>
            {
                var entry = slot.Installation;
                var current = entry;
                if (entry.Transaction is ModuleTransactionState.Downloading or ModuleTransactionState.Preparing or ModuleTransactionState.Activating)
                {
                    // The journal still points at the old committed version until handshake and data policy pass.
                    if (entry.CandidateVersion is { } candidate && candidate != entry.Version)
                        if (!await store.RemoveVersionAsync(entry.Id, candidate).ConfigureAwait(false))
                            current = entry with { Transaction = ModuleTransactionState.PendingCleanup, ErrorCode = "ModuleCleanupPending" };
                    if (current.Transaction != ModuleTransactionState.PendingCleanup)
                        current = entry with { Transaction = ModuleTransactionState.None, CandidateVersion = null, PreviousVersion = null, ErrorCode = "ModuleInterrupted" };
                    await store.WriteAsync(current, _lifetime.Token).ConfigureAwait(false);
                }
                if (current.Transaction is ModuleTransactionState.Cleaning or ModuleTransactionState.PendingCleanup)
                {
                    // An interrupted uninstall records CandidateVersion == Version.
                    // Other cleanup journals refer only to a retired/failed version.
                    var cleanup = current.CandidateVersion;
                    if (cleanup is not null && cleanup == current.Version && !IsPendingUninstall(current))
                        throw new InvalidDataException("ModuleStateInvalid");
                    if (cleanup is null || await store.RemoveVersionAsync(entry.Id, cleanup).ConfigureAwait(false))
                    {
                        current = CompleteRecoveredCleanup(current);
                    }
                    else current = current with { Transaction = ModuleTransactionState.PendingCleanup, ErrorCode = "ModuleCleanupPending" };
                    await store.WriteAsync(current, _lifetime.Token).ConfigureAwait(false);
                }
                if (!await store.RemoveStagingAsync(entry.Id).ConfigureAwait(false))
                {
                    current = current with { Transaction = ModuleTransactionState.PendingCleanup, ErrorCode = "ModuleCleanupPending" };
                    await store.WriteAsync(current, _lifetime.Token).ConfigureAwait(false);
                }
                lock (_sync) slot.Installation = current;
                if (current.Version is not null && !IsPendingUninstall(current))
                {
                    var manifest = await store.ReadManifestAsync(current.Id, current.Version, _lifetime.Token).ConfigureAwait(false);
                    lock (_sync) slot.Manifest = manifest;
                }
            }).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lock (_sync) slot.State = ModuleRunState.Faulted;
                logger.LogWarning("Feature module recovery isolated: {Category}", error.GetType().Name);
            }
        }
        ModuleSnapshot[] recovered;
        lock (_sync) recovered = slots.Select(slot => new ModuleSnapshot(slot.Installation, slot.State, slot.Manifest)).ToArray();
        var failures = ValidateRecoveredInstallations(recovered, Environment.OSVersion.Version.Build);
        foreach (var slot in slots)
        {
            if (failures.TryGetValue(slot.Installation.Id, out var failure))
            {
                lock (_sync)
                {
                    slot.State = ModuleRunState.Faulted;
                    slot.Manifest = null;
                    slot.Installation = slot.Installation with { ErrorCode = OperationErrorCode(failure) };
                }
                logger.LogWarning("Feature module recovery validation failed: {Category}", failure.Message);
                continue;
            }
            ModuleManifest? manifest;
            long generation;
            lock (_sync)
            {
                manifest = slot.Manifest;
                if (slot.State == ModuleRunState.Faulted || manifest is null || !slot.Installation.Enabled ||
                    IsRetirementOnly(slot.Installation.Id) || _startupRetirements.Contains(slot.Installation.Id)) continue;
                // Capture with the intent check. A queued activation must never adopt
                // the new generation created by a later Disable request.
                generation = slot.Generation;
            }
            try { await RunAsync(slot, async () =>
            {
                try { await ActivateAsync(slot, manifest, generation, recovered: true).ConfigureAwait(false); }
                catch (OperationCanceledException) when (IsStartupRetired(slot.Installation.Id))
                { /* Explicit disable owns retirement and its following stop. */ }
            }).ConfigureAwait(false); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                lock (_sync) slot.State = ModuleRunState.Faulted;
                logger.LogWarning("Feature module activation isolated: {Category}", error.GetType().Name);
            }
        }
        Notify();
    }

    internal static bool HasUnknownDataFormat(ModuleInstallation installation) =>
        installation is { Version: null, Enabled: false, DataVersion: 0, ErrorCode: "ModuleStateInvalid" };

    internal static bool IsPendingUninstall(ModuleInstallation installation) =>
        installation.Transaction is ModuleTransactionState.Cleaning or ModuleTransactionState.PendingCleanup &&
        !installation.Enabled && installation.Version is not null && installation.CandidateVersion == installation.Version;

    internal static ModuleInstallation CompleteRecoveredCleanup(ModuleInstallation installation) =>
        installation with
        {
            Version = IsPendingUninstall(installation) ? null : installation.Version,
            Transaction = ModuleTransactionState.None, CandidateVersion = null, PreviousVersion = null, ErrorCode = null,
        };

    // Inputs with a manifest have already passed the store's archive/inventory/hash
    // verification. Check each declaration once, then propagate availability
    // from leaves. Invalid packages and cycles never release their dependents.
    internal static IReadOnlyDictionary<string, Exception> ValidateRecoveredInstallations(
        IReadOnlyList<ModuleSnapshot> recovered, int windowsBuild)
    {
        var installed = new Dictionary<string, ModuleInstallation>(recovered.Count, StringComparer.Ordinal);
        foreach (var snapshot in recovered)
        {
            var entry = snapshot.Installation;
            if (snapshot.Manifest is { } verified && entry.Version == verified.Version && !IsPendingUninstall(entry))
                installed.Add(entry.Id, entry);
        }
        var failures = new Dictionary<string, Exception>(StringComparer.Ordinal);
        if (installed.Count == 0) return failures;
        var ready = new Queue<string>();
        var pending = new int[recovered.Count];
        var dependents = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        for (var index = 0; index < recovered.Count; index++)
        {
            var snapshot = recovered[index];
            var id = snapshot.Installation.Id;
            if (snapshot.Manifest is not { } manifest || !installed.ContainsKey(id)) continue;
            try { ValidateManifest(manifest, snapshot.Installation.DataVersion, installed, windowsBuild); }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                failures.Add(id, error);
                continue;
            }
            if (manifest.Dependencies.Length == 0) ready.Enqueue(id);
            else pending[index] = manifest.Dependencies.Length;
            foreach (var dependency in manifest.Dependencies)
            {
                if (!dependents.TryGetValue(dependency.Id, out var users))
                    dependents.Add(dependency.Id, users = []);
                users.Add(index);
            }
        }
        // Once version checks are complete, keep only unresolved IDs in the map.
        while (ready.TryDequeue(out var available))
        {
            installed.Remove(available);
            if (!dependents.TryGetValue(available, out var users)) continue;
            foreach (var index in users)
                if (--pending[index] == 0) ready.Enqueue(recovered[index].Installation.Id);
        }
        for (var index = 0; index < recovered.Count; index++)
        {
            if (pending[index] == 0) continue;
            var snapshot = recovered[index];
            var blocked = snapshot.Manifest!.Dependencies.First(dependency => installed.ContainsKey(dependency.Id));
            failures.Add(snapshot.Installation.Id, new InvalidDataException("DependencyUnavailable:" + blocked.Id));
        }
        return failures;
    }

    private void ValidateManifest(ModuleManifest manifest, int dataVersion)
    {
        Dictionary<string, ModuleInstallation> installed;
        lock (_sync) installed = _slots.Where(pair => pair.Value.Manifest is { } verified &&
                verified.Version == pair.Value.Installation.Version && !pair.Value.Removing && !IsPendingUninstall(pair.Value.Installation))
            .ToDictionary(pair => pair.Key, pair => pair.Value.Installation);
        ValidateManifest(manifest, dataVersion, installed, Environment.OSVersion.Version.Build);
    }
    private static void ValidateManifest(ModuleManifest manifest, int dataVersion,
        IReadOnlyDictionary<string, ModuleInstallation> installed, int windowsBuild)
    {
        ModuleContract.Validate(manifest, installed, windowsBuild);
        if (dataVersion > 0 && (dataVersion < manifest.Data.MinimumReadableVersion || dataVersion > manifest.Data.MaximumReadableVersion ||
            dataVersion != manifest.Data.Version)) throw new InvalidDataException("ModuleDataMigrationUnsupported");
    }
    // Called under _sync. Keep both possible versions available to the
    // dependency check until activation commits or its rollback completes.
    private static bool Supports(ModuleDependency dependency, string version)
    {
        var parsed = Version.Parse(version);
        return parsed >= Version.Parse(dependency.MinimumVersion) && parsed < Version.Parse(dependency.MaximumVersionExclusive);
    }

    // A disabled package can be the only link between a live worker and a
    // dependency. Visit each possible version once and check every incoming range.
    private IEnumerable<ModuleDependency> DependenciesOf(IEnumerable<ModuleManifest> roots)
    {
        var visited = new HashSet<ModuleManifest>(ReferenceEqualityComparer.Instance);
        var stack = new Stack<ModuleManifest>();
        void Add(ModuleManifest? manifest)
        {
            if (manifest is { Dependencies.Length: > 0 } && visited.Add(manifest)) stack.Push(manifest);
        }
        foreach (var root in roots) Add(root);
        while (stack.TryPop(out var manifest))
            foreach (var dependency in manifest.Dependencies)
            {
                yield return dependency;
                if (!_slots.TryGetValue(dependency.Id, out var target)) continue;
                Add(target.Manifest);
                Add(target.PendingManifest);
            }
    }

    private bool DependencyInUse(string id, string? replacement = null)
    {
        IEnumerable<ModuleManifest> ActiveRoots()
        {
            foreach (var other in _slots.Values)
            {
                if (other.Installation.Enabled && other.Manifest is { } active) yield return active;
                if (other.PendingManifest is { } pending) yield return pending;
            }
        }
        return DependenciesOf(ActiveRoots()).Any(dependency =>
            dependency.Id == id && (replacement is null || !Supports(dependency, replacement)));
    }

    private void ReserveDependencies(Slot slot, ModuleManifest manifest, long generation)
    {
        if (!IsCurrent(slot, generation) || slot.Removing) throw new OperationCanceledException("ModuleOperationRetired");
        if (ReferenceEquals(slot.PendingManifest, manifest)) return;
        foreach (var dependency in DependenciesOf([manifest]))
        {
            if (dependency.Id == manifest.Id || !_slots.TryGetValue(dependency.Id, out var target) ||
                target.Removing || IsPendingUninstall(target.Installation) ||
                target.Manifest is not { } installed || installed.Version != target.Installation.Version ||
                !Supports(dependency, installed.Version) ||
                target.PendingManifest is { } pending && !Supports(dependency, pending.Version))
                throw new InvalidDataException("DependencyUnavailable:" + dependency.Id);
        }
        if (manifest.Version != slot.Installation.Version && DependencyInUse(manifest.Id, manifest.Version))
            throw new InvalidOperationException("ModuleDependencyInUse");
        slot.PendingManifest = manifest;
    }

    public async Task InstallAsync(string id)
    {
        await InitializeAsync().ConfigureAwait(false);
        var slot = GetSlot(id);
        long generation;
        lock (_sync) generation = slot.Generation;
        await RunAsync(slot, async () =>
        {
            if (!IsCurrent(slot, generation)) throw new OperationCanceledException("ModuleOperationRetired");
            var package = GetPackage(id) ?? throw new IOException("ModuleCatalogUnavailable");
            var old = slot.Installation;
            if (old.Version is { } installedVersion && Version.Parse(package.Version) < Version.Parse(installedVersion))
                throw new InvalidDataException("ModuleDowngradeRejected");
            if (old.Version == package.Version && old.Transaction == ModuleTransactionState.None)
            { if (!old.Enabled || slot.State != ModuleRunState.Running) await EnableCoreAsync(slot, generation).ConfigureAwait(false); return; }
            if (old.Transaction != ModuleTransactionState.None) throw new IOException("ModuleCleanupPending");
            var transaction = old with { Transaction = ModuleTransactionState.Downloading, CandidateVersion = package.Version,
                PreviousVersion = old.Version, ErrorCode = null };
            await PublishInstallationAsync(slot, transaction).ConfigureAwait(false);
            var switched = false;
            ModuleManifest? candidateManifest = null;
            try
            {
                Dictionary<string, ModuleInstallation> installed;
                lock (_sync) installed = _slots.ToDictionary(pair => pair.Key, pair => pair.Value.Installation);
                ModuleManifest manifest;
                using (var preparation = BeginCall(slot, _lifetime.Token, generation))
                    manifest = await store.PrepareAsync(package, installed, preparation.Token).ConfigureAwait(false);
                ValidateManifest(manifest, old.DataVersion);
                candidateManifest = manifest;
                lock (_sync) ReserveDependencies(slot, manifest, generation);
                generation = Retire(slot, generation);
                switched = true;
                if (!await StopWorkerAsync(slot).ConfigureAwait(false)) throw new IOException("ModuleStopUnconfirmed");
                await PublishInstallationAsync(slot, transaction with { Transaction = ModuleTransactionState.Activating,
                    DataVersion = manifest.Data.Version }).ConfigureAwait(false);
                // Commit after the handshake, before the candidate becomes callable.
                await ActivateAsync(slot, manifest, generation, new(id, package.Version, true, manifest.Data.Version,
                    ModuleTransactionState.Cleaning, CandidateVersion: old.Version)).ConfigureAwait(false);
            }
            catch (Exception error) when (error is not OutOfMemoryException)
            {
                // Activation drains a failed candidate. Unconfirmed exit keeps
                // the owner and a cleanup receipt, even on a failed handshake.
                var stopped = !switched || slot.Worker is null;
                var clean = stopped && await store.RemoveVersionAsync(id, package.Version).ConfigureAwait(false);
                var stagingClean = await store.RemoveStagingAsync(id).ConfigureAwait(false);
                var rollback = old with { ErrorCode = error.Message.StartsWith("HostInterfaceRequired:", StringComparison.Ordinal) ? error.Message : "ModuleActivationFailed",
                    Transaction = clean && stagingClean ? ModuleTransactionState.None : ModuleTransactionState.PendingCleanup,
                    DataVersion = switched ? Math.Max(old.DataVersion, candidateManifest?.Data.Version ?? 0) : old.DataVersion,
                    CandidateVersion = clean ? null : package.Version };
                await PublishInstallationAsync(slot, rollback).ConfigureAwait(false);
                if (switched && old.Version is { } version && old.Enabled && stopped && IsCurrent(slot, generation))
                {
                    var previous = await store.ReadManifestAsync(id, version, _lifetime.Token).ConfigureAwait(false);
                    ValidateManifest(previous, old.DataVersion);
                    await ActivateAsync(slot, previous, generation).ConfigureAwait(false);
                }
                throw;
            }
            // The new version is now committed. Cleanup failure must never enter the activation rollback path.
            var cleanup = slot.Installation;
            var cleanupVersion = cleanup.CandidateVersion;
            var completed = (cleanupVersion is null || await store.RemoveVersionAsync(id, cleanupVersion).ConfigureAwait(false)) &&
                await store.RemoveStagingAsync(id).ConfigureAwait(false);
            await PublishInstallationAsync(slot, cleanup with { Transaction = completed ? ModuleTransactionState.None : ModuleTransactionState.PendingCleanup,
                CandidateVersion = completed ? null : cleanupVersion, ErrorCode = completed ? cleanup.ErrorCode : "ModuleCleanupPending" }).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
    public async Task EnableAsync(string id)
    {
        await InitializeAsync().ConfigureAwait(false);
        var slot = GetSlot(id);
        long generation;
        lock (_sync) generation = slot.Generation;
        await RunAsync(slot, () => EnableCoreAsync(slot, generation)).ConfigureAwait(false);
    }
    private async Task EnableCoreAsync(Slot slot, long expectedGeneration)
    {
        if (IsRetirementOnly(slot.Installation.Id)) throw new InvalidDataException("ModuleNotOfficial");
        if (slot.Installation.Version is not { } version) throw new IOException("ModuleNotInstalled");
        if (slot.State == ModuleRunState.Running && slot.Installation.Enabled) return;
        if (IsPendingUninstall(slot.Installation) ||
            slot.Installation.Transaction is not (ModuleTransactionState.None or ModuleTransactionState.PendingCleanup)) throw new IOException("ModuleCleanupPending");
        var generation = Retire(slot, expectedGeneration);
        if (!await StopWorkerAsync(slot).ConfigureAwait(false)) throw new IOException("ModuleStopUnconfirmed");
        var manifest = await store.ReadManifestAsync(slot.Installation.Id, version, _lifetime.Token).ConfigureAwait(false);
        ValidateManifest(manifest, slot.Installation.DataVersion);
        await ActivateAsync(slot, manifest, generation, slot.Installation with { Enabled = true, ErrorCode = null }).ConfigureAwait(false);
    }
    public async Task DisableAsync(string id)
    {
        Slot? retired;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!ModuleContract.ValidId(id)) throw new InvalidDataException("ModuleNotOfficial");
            if (_initialization?.IsCompleted != true) _startupRetirements.Add(id);
            _slots.TryGetValue(id, out retired);
        }
        // A partially initialized module may already be visible while another module
        // is handshaking. Withdraw/cancel it now; never create a competing startup owner.
        if (retired is not null) Retire(retired);
        try
        {
            await InitializeAsync().ConfigureAwait(false);
            var slot = GetSlot(id);
            if (!ReferenceEquals(slot, retired)) Retire(slot);
            await RunAsync(slot, () => DisableCoreAsync(slot)).ConfigureAwait(false);
        }
        finally { lock (_sync) _startupRetirements.Remove(id); }
    }
    private async Task DisableCoreAsync(Slot slot)
    {
        // A failed journal write must not strand a withdrawn process. Keep
        // the last durable preference visible so the operation can be retried.
        try
        {
            var current = slot.Installation;
            await PublishInstallationAsync(slot, current with
            {
                Enabled = false,
                ErrorCode = current.ErrorCode == "ModuleStopUnconfirmed" ? null : current.ErrorCode,
            }).ConfigureAwait(false);
        }
        finally
        {
            if (!await StopWorkerAsync(slot).ConfigureAwait(false)) throw new IOException("ModuleStopUnconfirmed");
        }
    }

    private bool IsStartupRetired(string id) { lock (_sync) return _startupRetirements.Contains(id); }
    public async Task UninstallAsync(string id)
    {
        await InitializeAsync().ConfigureAwait(false);
        var slot = GetSlot(id);
        lock (_sync)
        {
            if (slot.Removing || DependencyInUse(id)) throw new InvalidOperationException("ModuleDependencyInUse");
            slot.Removing = true;
        }
        try
        {
            Retire(slot);
            await RunAsync(slot, async () =>
            {
                var version = slot.Installation.Version;
                await DisableCoreAsync(slot).ConfigureAwait(false);
                // Keep any earlier cleanup obligation until it really completes; do not overwrite its journal.
                if (slot.Installation.CandidateVersion is { } prior && prior != version &&
                    !await store.RemoveVersionAsync(id, prior).ConfigureAwait(false))
                    throw new IOException("ModuleCleanupPending");
                await PublishInstallationAsync(slot, slot.Installation with { Transaction = ModuleTransactionState.Cleaning, CandidateVersion = version }).ConfigureAwait(false);
                var clean = version is null || await store.RemoveVersionAsync(id, version).ConfigureAwait(false);
                clean = await store.RemoveStagingAsync(id).ConfigureAwait(false) && clean;
                await PublishInstallationAsync(slot, slot.Installation with { Version = null, Enabled = false,
                    Transaction = clean ? ModuleTransactionState.None : ModuleTransactionState.PendingCleanup,
                    CandidateVersion = clean ? null : version, ErrorCode = clean ? null : "ModuleCleanupPending" }).ConfigureAwait(false);
                if (clean) lock (_sync) slot.Manifest = null;
            }).ConfigureAwait(false);
        }
        finally { lock (_sync) slot.Removing = false; }
    }
    private bool IsCurrent(Slot slot, long generation) { lock (_sync) return !_disposed && slot.Generation == generation; }
    private long Retire(Slot slot, long? expectedGeneration = null)
    {
        CancellationTokenSource previous;
        long generation;
        lock (_sync)
        {
            if (expectedGeneration is { } expected && (_disposed || slot.Generation != expected))
                throw new OperationCanceledException("ModuleOperationRetired");
            previous = slot.Requests; slot.Canceling.Add(previous);
            slot.Requests = new(); slot.Island = null;
            generation = ++slot.Generation;
            if (slot.State is ModuleRunState.Running or ModuleRunState.Starting) slot.State = ModuleRunState.Stopping;
            ScheduleExpiry();
        }
        try { previous.Cancel(); } // no user callback while the runtime lock is held
        finally
        {
            lock (_sync)
            {
                slot.Canceling.Remove(previous);
                if (!slot.Calls.ContainsKey(previous)) previous.Dispose();
            }
        }
        Notify();
        return generation;
    }
    private async Task ActivateAsync(Slot slot, ModuleManifest manifest, long generation,
        ModuleInstallation? commit = null, bool recovered = false)
    {
        lock (_sync)
        {
            // Installation and removal await initialization. The recovered graph
            // is fixed until every startup attempt has finished or been retired.
            if (recovered)
            {
                if (!IsCurrent(slot, generation)) throw new OperationCanceledException("ModuleOperationRetired");
            }
            else ReserveDependencies(slot, manifest, generation);
            slot.State = ModuleRunState.Starting;
        }
        Notify();
        using var token = BeginCall(slot, _lifetime.Token, generation);
        ModuleWorkerClient? worker = null;
        try
        {
            worker = await ModuleWorkerClient.StartAsync(Path.Combine(store.GetVersionDirectory(manifest.Id, manifest.Version), manifest.EntryPoint),
                store.GetDataDirectory(manifest.Id), manifest, token.Token,
                retained => { lock (_sync) slot.Worker = retained; }).ConfigureAwait(false);
            lock (_sync) slot.Worker = worker;
            if (manifest.Ui.Settings.Length > 0)
            {
                var settings = await store.ReadSettingsAsync(manifest.Id, token.Token).ConfigureAwait(false);
                var values = ResolveSettings(manifest, settings);
                await worker.RequestAsync("settings", JsonSerializer.SerializeToElement(values), token.Token).ConfigureAwait(false);
            }
            worker.Exited += (_, _) => WorkerExited(slot, worker, generation);
            if (!IsCurrent(slot, generation)) throw new OperationCanceledException("ModuleOperationRetired");
            if (!worker.IsAlive) throw new IOException("ModuleCrashed");
            // While storage is pending the old manifest stays paired with the
            // old version and no action is admitted to the new process.
            if (commit is not null) await store.WriteAsync(commit, token.Token).ConfigureAwait(false);
            lock (_sync)
            {
                if (commit is not null) slot.Installation = commit;
                slot.Manifest = manifest;
                // A withdrawal racing the atomic rename owns the next stop.
                // Never revive its generation or roll back a durable commit.
                if (IsCurrent(slot, generation))
                {
                    if (slot.State == ModuleRunState.Starting && worker.IsAlive) slot.State = ModuleRunState.Running;
                    else
                    {
                        slot.State = ModuleRunState.Faulted;
                        slot.Installation = slot.Installation with { ErrorCode = "ModuleCrashed" };
                    }
                }
            }
        }
        catch (Exception error)
        {
            if (worker is not null && !await StopWorkerAsync(slot).ConfigureAwait(false))
                throw new IOException("ModuleStopUnconfirmed", error);
            lock (_sync) slot.State = ModuleRunState.Faulted;
            throw;
        }
        Notify();
    }
    private void WorkerExited(Slot slot, ModuleWorkerClient worker, long generation)
    {
        lock (_sync)
        {
            if (slot.Worker != worker || slot.Generation != generation || _disposed ||
                slot.State is not (ModuleRunState.Starting or ModuleRunState.Running)) return;
            slot.State = ModuleRunState.Faulted; slot.Island = null;
            slot.Installation = slot.Installation with { ErrorCode = "ModuleCrashed" };
            ScheduleExpiry();
        }
        Notify(); // explicit enable/retry required; no automatic restart/backoff loop
    }
    private async Task<bool> StopWorkerAsync(Slot slot)
    {
        ModuleWorkerClient? worker;
        lock (_sync) { worker = slot.Worker; if (worker is not null) slot.State = ModuleRunState.Stopping; }
        if (worker is not null && !await worker.StopAsync().ConfigureAwait(false))
        { lock (_sync) slot.State = ModuleRunState.Faulted; return false; }
        if (worker is not null) await worker.DisposeAsync().ConfigureAwait(false);
        lock (_sync) { slot.Worker = null; slot.State = ModuleRunState.Stopped; }
        Notify(); return true;
    }
    private async Task PublishInstallationAsync(Slot slot, ModuleInstallation installation)
    {
        await store.WriteAsync(installation, _lifetime.Token).ConfigureAwait(false);
        lock (_sync)
        {
            // A process can exit while a cleanup receipt is being written.
            slot.Installation = slot.State == ModuleRunState.Faulted && slot.Installation.ErrorCode == "ModuleCrashed" &&
                installation.Enabled && installation.ErrorCode is null ? installation with { ErrorCode = "ModuleCrashed" } : installation;
        }
        Notify();
    }
    private async Task RunAsync(Slot slot, Func<Task> operation, bool clearingData = false)
    {
        // Join the per-module queue before dispatching work. A later disable
        // must not overtake a queued activation and allow it to revive a worker.
        await slot.Gate.WaitAsync(_lifetime.Token).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!clearingData && HasUnknownDataFormat(slot.Installation)) throw new InvalidDataException("ModuleStateInvalid");
            await Task.Run(operation, _lifetime.Token).ConfigureAwait(false);
        }
        catch (Exception error) when (error is not OutOfMemoryException)
        {
            logger.LogWarning("Feature module {Id} operation failed: {Category}", slot.Installation.Id, error.GetType().Name);
            lock (_sync)
            {
                if (slot.State == ModuleRunState.Starting || slot.State == ModuleRunState.Stopped && slot.Installation.Enabled)
                    slot.State = ModuleRunState.Faulted;
                // The last durable receipt still identifies the committed
                // version and cleanup target if the rollback/final write fails.
                var current = slot.Installation;
                if (!HasUnknownDataFormat(current)) slot.Installation = current with
                {
                    ErrorCode = OperationErrorCode(error),
                    Transaction = current.Transaction == ModuleTransactionState.None
                        ? ModuleTransactionState.None : ModuleTransactionState.PendingCleanup,
                };
            }
            Notify(); throw;
        }
        finally
        {
            lock (_sync) slot.PendingManifest = null;
            slot.Gate.Release();
        }
    }
    private static string OperationErrorCode(Exception error) =>
        error.Message.Length <= 256 && (error.Message.StartsWith("Module", StringComparison.Ordinal) ||
            error.Message.StartsWith("HostInterfaceRequired:", StringComparison.Ordinal) ||
            error.Message.StartsWith("RequiredCapabilityMissing:", StringComparison.Ordinal) ||
            error.Message.StartsWith("DependencyUnavailable:", StringComparison.Ordinal)) ? error.Message : "ModuleOperationFailed";

    public Task<ModuleReply> InvokeAsync(string id, string action, JsonElement payload, CancellationToken token) =>
        InvokeCoreAsync(id, null, action, payload, token);

    internal Task<ModuleReply> InvokeAsync(ModuleManifest manifest, string action, JsonElement payload, CancellationToken token) =>
        InvokeCoreAsync(manifest.Id, manifest, action, payload, token);

    private async Task<ModuleReply> InvokeCoreAsync(string id, ModuleManifest? expected, string action, JsonElement payload, CancellationToken token)
    {
        await InitializeAsync().WaitAsync(token).ConfigureAwait(false);
        var slot = GetSlot(id);
        ModuleWorkerClient worker; long generation;
        lock (_sync)
        {
            if (!slot.Installation.Enabled || slot.State != ModuleRunState.Running || slot.Worker is null ||
                slot.Manifest is null || expected is not null && !ReferenceEquals(slot.Manifest, expected) ||
                !slot.Manifest.Ui.Pages.SelectMany(p => p.Actions).Any(a => a.Id == action))
                throw new IOException("ModuleActionUnavailable");
            worker = slot.Worker; generation = slot.Generation;
        }
        using var stop = BeginCall(slot, token, generation);
        var result = await worker.RequestAsync("action", JsonSerializer.SerializeToElement(new { action, input = payload }), stop.Token).ConfigureAwait(false);
        lock (_sync)
        {
            if (!IsCurrent(slot, generation) || slot.State != ModuleRunState.Running) throw new OperationCanceledException("ModuleResultExpired");
            if (result.Island is { } island)
            {
                var now = DateTimeOffset.UtcNow;
                var manifest = slot.Manifest!;
                if (!ModuleContract.HasCapability(manifest, "island.content") || island.ExpiresAt <= now ||
                    island.ExpiresAt > now.AddMinutes(1) || island.Actions is null or { Length: > 4 } ||
                    island.Compact?.Key is not { } compact || island.Expanded?.Key is not { } expanded ||
                    !manifest.Resources["en-US"].ContainsKey(compact) || !manifest.Resources["en-US"].ContainsKey(expanded) ||
                    island.Actions.Any(a => a is null || !manifest.Ui.Pages.SelectMany(p => p.Actions)
                        .Any(allowed => allowed.Id == a.Id && allowed.Label == a.Label)))
                    throw new InvalidDataException("ModuleIslandInvalid");
                slot.Island = island; ScheduleExpiry();
            }
        }
        if (result.Island is not null) Notify();
        return result;
    }
    private void ScheduleExpiry()
    {
        _islandSnapshot = null;
        if (_disposed) return;
        var deadline = default(DateTimeOffset);
        foreach (var slot in _slots.Values)
            if (slot.Island is { } island && (deadline == default || island.ExpiresAt < deadline)) deadline = island.ExpiresAt;
        _nextExpiry = deadline;
        if (deadline == default) { _expiry?.Dispose(); _expiry = null; return; }
        _expiry ??= new Timer(_ => Expire(), null, Timeout.Infinite, Timeout.Infinite);
        _expiry.Change(TimeSpan.FromMilliseconds(Math.Max(1, (deadline - DateTimeOffset.UtcNow).TotalMilliseconds)), Timeout.InfiniteTimeSpan);
    }
    private void Expire()
    {
        lock (_sync)
        {
            if (_disposed || _expiry is null) return;
            var now = DateTimeOffset.UtcNow;
            foreach (var slot in _slots.Values) if (slot.Island?.ExpiresAt <= now) slot.Island = null;
            ScheduleExpiry();
        }
        Notify();
    }
    public Task<Dictionary<string, string>> ReadSettingsAsync(string id, CancellationToken token) => store.ReadSettingsAsync(id, token);
    public Task WriteSettingAsync(string id, string key, string value, CancellationToken token) =>
        ApplySettingsAsync(id, null, new(StringComparer.Ordinal) { [key] = value }, token);

    // Freeze a page edit before waiting for a concurrent operation. An update
    // may replace this manifest while the retiring view is still on screen.
    internal Task WriteSettingsAsync(ModuleManifest manifest, IReadOnlyDictionary<string, string> changes, CancellationToken token) =>
        ApplySettingsAsync(manifest.Id, manifest, new(changes, StringComparer.Ordinal), token);

    private static Dictionary<string, string> ResolveSettings(ModuleManifest manifest,
        Dictionary<string, string>? stored, Dictionary<string, string>? changes = null)
    {
        var values = new Dictionary<string, string>(manifest.Ui.Settings.Length, StringComparer.Ordinal);
        var applied = 0;
        foreach (var setting in manifest.Ui.Settings)
        {
            string value;
            if (changes is not null && changes.TryGetValue(setting.Id, out var edit))
            {
                applied++;
                value = edit;
            }
            else value = stored?.GetValueOrDefault(setting.Id, setting.DefaultValue) ?? setting.DefaultValue;
            if (value is null or { Length: > 4096 } || setting.Kind == "boolean" && value is not ("true" or "false"))
                throw new InvalidDataException("ModuleSettingInvalid");
            values.Add(setting.Id, value);
        }
        if (changes is not null && (applied == 0 || applied != changes.Count)) throw new InvalidDataException("ModuleSettingInvalid");
        return values;
    }

    private async Task ApplySettingsAsync(string id, ModuleManifest? expected, Dictionary<string, string> changes, CancellationToken token)
    {
        await InitializeAsync().WaitAsync(token).ConfigureAwait(false);
        var slot = GetSlot(id);
        await slot.Gate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            ModuleWorkerClient worker; long generation; ModuleManifest manifest;
            lock (_sync)
            {
                if (slot.State != ModuleRunState.Running || !slot.Installation.Enabled || slot.Worker is null ||
                    slot.Manifest is null || expected is not null && !ReferenceEquals(expected, slot.Manifest))
                    throw new IOException("ModuleNotRunning");
                manifest = slot.Manifest; worker = slot.Worker; generation = slot.Generation;
            }
            using var stop = BeginCall(slot, token, generation);
            // A full page provides every value. Partial agent updates preserve
            // other declared settings and ignore removed declarations.
            var settings = changes.Count < manifest.Ui.Settings.Length
                ? await store.ReadSettingsAsync(id, stop.Token).ConfigureAwait(false) : null;
            var values = ResolveSettings(manifest, settings, changes);
            await worker.RequestAsync("settings", JsonSerializer.SerializeToElement(values), stop.Token).ConfigureAwait(false);
            if (!IsCurrent(slot, generation)) throw new OperationCanceledException("ModuleResultExpired");
            try { await store.WriteSettingsAsync(id, values, stop.Token).ConfigureAwait(false); }
            catch (Exception error)
            {
                // Acknowledged settings must not diverge from the durable preference after a failed write.
                Retire(slot);
                var stopped = await StopWorkerAsync(slot).ConfigureAwait(false);
                lock (_sync)
                {
                    slot.State = ModuleRunState.Faulted;
                    slot.Installation = slot.Installation with { ErrorCode = stopped ? OperationErrorCode(error) : "ModuleStopUnconfirmed" };
                }
                Notify();
                if (!stopped) throw new IOException("ModuleStopUnconfirmed", error);
                throw;
            }
        }
        finally { slot.Gate.Release(); }
    }
    public async Task ClearDataAsync(string id)
    {
        await InitializeAsync().ConfigureAwait(false);
        var slot = GetSlot(id);
        await RunAsync(slot, async () =>
        {
            if (slot.Installation.Enabled || slot.Worker is not null) throw new IOException("ModuleDisableBeforeDataRemoval");
            await store.ClearDataAsync(id).ConfigureAwait(false);
            await PublishInstallationAsync(slot, slot.Installation with { DataVersion = slot.Manifest?.Data.Version ?? 0, ErrorCode = null }).ConfigureAwait(false);
        }, clearingData: true).ConfigureAwait(false);
    }
    public async Task RetryCleanupAsync(string id)
    {
        await InitializeAsync().ConfigureAwait(false);
        var slot = GetSlot(id);
        long generation;
        lock (_sync) generation = slot.Generation;
        await RunAsync(slot, async () =>
        {
            var current = slot.Installation;
            if (current.Transaction != ModuleTransactionState.PendingCleanup) return;
            var version = current.CandidateVersion;
            if (version is not null && version == current.Version && !IsPendingUninstall(current))
                throw new InvalidDataException("ModuleStateInvalid");
            // A retired old package can be cleaned while the committed current worker keeps running.
            var runningCurrent = slot.State == ModuleRunState.Running && current.Version is not null && current.Version != version;
            if (!runningCurrent && !await StopWorkerAsync(slot).ConfigureAwait(false) ||
                version is not null && !await store.RemoveVersionAsync(id, version).ConfigureAwait(false))
                throw new IOException("ModuleCleanupPending");
            if (!await store.RemoveStagingAsync(id).ConfigureAwait(false)) throw new IOException("ModuleCleanupPending");
            var completed = CompleteRecoveredCleanup(current);
            await PublishInstallationAsync(slot, completed).ConfigureAwait(false);
            if (completed.Version is null) lock (_sync) slot.Manifest = null;
            if (!runningCurrent && completed.Enabled && completed.Version is not null && IsCurrent(slot, generation))
                await EnableCoreAsync(slot, generation).ConfigureAwait(false);
        }).ConfigureAwait(false);
    }
    private CallLifetime BeginCall(Slot slot, CancellationToken token, long expectedGeneration)
    {
        lock (_sync)
        {
            if (slot.Generation != expectedGeneration) throw new OperationCanceledException("ModuleOperationRetired");
            if (_disposed || slot.Calls.Values.Sum() >= 8) throw new IOException("ModuleRequestUnavailable");
            var source = slot.Requests;
            var linked = CancellationTokenSource.CreateLinkedTokenSource(token, source.Token, _lifetime.Token);
            slot.Calls[source] = slot.Calls.GetValueOrDefault(source) + 1;
            return new(this, slot, source, linked);
        }
    }
    private sealed class CallLifetime(FeatureModuleRuntime runtime, Slot slot, CancellationTokenSource source, CancellationTokenSource linked) : IDisposable
    {
        public CancellationToken Token => linked.Token;
        public void Dispose()
        {
            linked.Dispose();
            lock (runtime._sync)
            {
                if (--slot.Calls[source] == 0)
                {
                    slot.Calls.Remove(source);
                    // Disposal retires slots one at a time. A sibling's last
                    // response may finish after shutdown starts but before
                    // Retire takes ownership of that sibling's current source.
                    if (source != slot.Requests && !slot.Canceling.Contains(source)) source.Dispose();
                }
            }
        }
    }
    public ValueTask DisposeAsync()
    {
        lock (_sync) return new(_disposal ??= Task.Run(DisposeCoreAsync));
    }
    private async Task DisposeCoreAsync()
    {
        Slot[] slots;
        lock (_sync) { _disposed = true; slots = _slots.Values.ToArray(); _expiry?.Dispose(); _expiry = null; }
        foreach (var slot in slots) Retire(slot);
        await _lifetime.CancelAsync().ConfigureAwait(false);
        foreach (var slot in slots)
        {
            await slot.Gate.WaitAsync().ConfigureAwait(false);
            try { await StopWorkerAsync(slot).ConfigureAwait(false); } finally { slot.Gate.Release(); }
        }
    }
}
