// SPDX-FileCopyrightText: 2026 Progmasoft <support@progmasoft.com>
// SPDX-License-Identifier: MIT

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace Progmasoft.Tazel.CadreCeleste;

/// <summary>Evaluation context passed to node evaluators for dynamic dependency reads.</summary>
public interface IEvaluationContext
{
    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency of the current node.</summary>
    ValueTask<TValue> GetAsync<TValue>(NodeKey key);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency of the current node.</summary>
    ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency, returning the untyped value.</summary>
    ValueTask<object?> GetAsync(NodeKey key);

    /// <summary>Evaluates and records <paramref name="key"/> as an ordered dependency, returning the untyped value.</summary>
    ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel);
}

/// <summary>
/// Demand-driven, revision-based incremental evaluation engine with ordered dynamic dependencies,
/// content-hash change pruning, async evaluation without restarts, and no eager reverse-edge fanout.
/// </summary>
public sealed class GraphEngine
{
    /// <summary>Async evaluator function registered for a node kind.</summary>
    public delegate ValueTask<object?> NodeEvaluator(NodeKey key, IEvaluationContext context, CancellationToken cancel);

    /// <summary>Lazy resolver function for unknown inputs of a node kind.</summary>
    public delegate ValueTask<(object? Value, ContentHash Hash)> InputResolver(NodeKey key, CancellationToken cancel);

    private readonly KeyInterner _interner = new();
    private readonly ConcurrentDictionary<string, NodeEvaluator> _evaluators = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, InputResolver> _inputResolvers = new(StringComparer.Ordinal);
    private readonly Lock _stateGate = new();
    private readonly Dictionary<int, NodeRecord> _nodes = [];
    private readonly ConcurrentDictionary<(int Id, long Revision), Task<NodeRecord>> _inFlight = [];

    private long _revision = 1;
    private long _greenHits;
    private long _redEvaluations;
    private long _prunedEvaluations;

    /// <summary>When false (<c>--notrack-inc-state</c>), dependency lists are not retained and every evaluation runs fresh.</summary>
    public bool TrackIncrementalState { get; set; } = true;

    /// <summary>Current global revision counter.</summary>
    public long Revision => Volatile.Read(ref _revision);

    /// <summary>Registers an async evaluator for all nodes of <paramref name="kind"/>.</summary>
    public void Register(string kind, NodeEvaluator evaluator)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(evaluator);
        _evaluators[kind] = evaluator;
    }

    /// <summary>Registers a lazy resolver for unknown inputs of <paramref name="kind"/>.</summary>
    public void RegisterInputResolver(string kind, InputResolver resolver)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(kind);
        ArgumentNullException.ThrowIfNull(resolver);
        _inputResolvers[kind] = resolver;
    }

    /// <summary>
    /// Sets an input node's value. Advances the global revision only if the content hash changed,
    /// so saving an unchanged file invalidates nothing.
    /// </summary>
    public bool SetInput(NodeKey key, object? value) => SetInput(key, value, ContentHash.FromValue(value));

    /// <summary>
    /// Sets an input node's value with an explicit content hash. Advances the global revision only if the hash changed.
    /// </summary>
    public bool SetInput(NodeKey key, object? value, ContentHash contentHash)
    {
        var id = _interner.Intern(key);
        lock (_stateGate)
        {
            if (_nodes.TryGetValue(id, out var existing) && existing.IsInput && !existing.Unknown && existing.Hash == contentHash)
            {
                existing.Value = value;
                existing.ValuePresent = true;
                return false;
            }

            var nextRev = ++_revision;
            _nodes[id] = new NodeRecord
            {
                Id = id,
                IsInput = true,
                Unknown = false,
                Value = value,
                ValuePresent = true,
                Hash = contentHash,
                ChangedAt = nextRev,
                VerifiedAt = nextRev,
                Dependencies = [],
            };
            return true;
        }
    }

    /// <summary>Marks one input node as unknown so it is lazily checked when next read.</summary>
    public void MarkInputUnknown(NodeKey key)
    {
        if (!_interner.TryGetId(key, out var id))
        {
            return;
        }

        lock (_stateGate)
        {
            if (_nodes.TryGetValue(id, out var node) && node.IsInput)
            {
                node.Unknown = true;
                _revision++;
            }
        }
    }

    /// <summary>Marks every input node as unknown (e.g. after a restart or watcher overflow).</summary>
    public void MarkAllInputsUnknown()
    {
        lock (_stateGate)
        {
            var touched = false;
            foreach (var node in _nodes.Values)
            {
                if (node.IsInput)
                {
                    node.Unknown = true;
                    touched = true;
                }
            }

            if (touched)
            {
                _revision++;
            }
        }
    }

    /// <summary>Drops cached non-input values while retaining their hashes and dependencies for pruning.</summary>
    public void DiscardAnalysisCache()
    {
        lock (_stateGate)
        {
            foreach (var node in _nodes.Values)
            {
                if (!node.IsInput)
                {
                    node.Value = null;
                    node.ValuePresent = false;
                }
            }
        }
    }

    /// <summary>Evaluates <paramref name="key"/> at the current revision.</summary>
    public ValueTask<TValue> GetAsync<TValue>(NodeKey key) => GetAsync<TValue>(key, CancellationToken.None);

    /// <summary>Evaluates <paramref name="key"/> at the current revision.</summary>
    public async ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel)
    {
        var value = await GetAsync(key, cancel).ConfigureAwait(false);
        return value is null ? default! : (TValue)value;
    }

    /// <summary>Evaluates <paramref name="key"/> at the current revision, returning the untyped value.</summary>
    public ValueTask<object?> GetAsync(NodeKey key) => GetAsync(key, CancellationToken.None);

    /// <summary>Evaluates <paramref name="key"/> at the current revision, returning the untyped value.</summary>
    public async ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel)
    {
        var record = await EvaluateInternalAsync(key, Revision, ImmutableList<int>.Empty, cancel).ConfigureAwait(false);
        if (record.Error is not null)
        {
            throw record.Error;
        }

        return record.Value;
    }

    /// <summary>Captures a point-in-time introspection snapshot for <c>tazel dump</c>.</summary>
    public GraphSnapshot Snapshot()
    {
        lock (_stateGate)
        {
            var entries = new List<GraphNodeSnapshot>(_nodes.Count);
            foreach (var node in _nodes.Values)
            {
                var key = _interner.GetKey(node.Id);
                var deps = node.Dependencies.Select(depId => _interner.GetKey(depId)).ToArray();
                entries.Add(new GraphNodeSnapshot(
                    key,
                    node.IsInput,
                    node.ChangedAt,
                    node.VerifiedAt,
                    node.Hash,
                    node.ValuePresent,
                    node.Error?.Message,
                    deps));
            }

            return new GraphSnapshot(
                _revision,
                Volatile.Read(ref _greenHits),
                Volatile.Read(ref _redEvaluations),
                Volatile.Read(ref _prunedEvaluations),
                entries);
        }
    }

    /// <summary>
    /// Restores persisted node metadata (revisions, content hashes, and ordered dependency edges) from a
    /// <see cref="GraphSnapshot"/> on cold daemon startup. Values remain evicted until re-evaluated or re-supplied.
    /// </summary>
    public void RestoreMetadata(GraphSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        lock (_stateGate)
        {
            if (snapshot.Revision > _revision)
            {
                _revision = snapshot.Revision;
            }

            foreach (var node in snapshot.Nodes)
            {
                var id = _interner.Intern(node.Key);
                var depIds = new int[node.Dependencies.Count];
                for (var i = 0; i < node.Dependencies.Count; i++)
                {
                    depIds[i] = _interner.Intern(node.Dependencies[i]);
                }

                _nodes[id] = new NodeRecord
                {
                    Id = id,
                    IsInput = node.IsInput,
                    Unknown = false,
                    Value = null,
                    ValuePresent = false,
                    Error = node.ErrorMessage is null ? null : new InvalidOperationException(node.ErrorMessage),
                    Hash = node.Hash,
                    ChangedAt = node.ChangedAt,
                    VerifiedAt = node.VerifiedAt,
                    Dependencies = depIds,
                };
            }
        }
    }

    private async Task<NodeRecord> EvaluateInternalAsync(
        NodeKey key, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        var id = _interner.Intern(key);
        var cycleIndex = stack.IndexOf(id);
        if (cycleIndex >= 0)
        {
            var chain = stack.Skip(cycleIndex).Append(id).Select(nodeId => _interner.GetKey(nodeId)).ToList();
            throw new CycleException(chain);
        }

        if (TryGetVerified(id, targetRevision, out var cached))
        {
            return cached;
        }

        var flightKey = (id, targetRevision);
        var task = _inFlight.GetOrAdd(flightKey, _ => ComputeNodeAsync(id, key, targetRevision, stack.Add(id), cancel));
        try
        {
            return await task.ConfigureAwait(false);
        }
        finally
        {
            _inFlight.TryRemove(flightKey, out _);
        }
    }

    private bool TryGetVerified(int id, long targetRevision, out NodeRecord record)
    {
        lock (_stateGate)
        {
            if (_nodes.TryGetValue(id, out var existing) &&
                existing.VerifiedAt == targetRevision &&
                !existing.Unknown &&
                (existing.ValuePresent || existing.Error is not null))
            {
                record = existing;
                return true;
            }
        }

        record = null!;
        return false;
    }

    private async Task<NodeRecord> ComputeNodeAsync(
        int id, NodeKey key, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        NodeRecord? previous;
        lock (_stateGate)
        {
            _nodes.TryGetValue(id, out previous);
        }

        if (previous is { IsInput: true })
        {
            return await VerifyInputAsync(key, previous, targetRevision, cancel).ConfigureAwait(false);
        }

        if (TrackIncrementalState && previous is not null && (previous.ValuePresent || previous.Error is not null))
        {
            if (await AreDependenciesGreenAsync(previous, targetRevision, stack, cancel).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _greenHits);
                lock (_stateGate)
                {
                    previous.VerifiedAt = targetRevision;
                }

                return previous;
            }
        }

        return await RunEvaluatorAsync(id, key, previous, targetRevision, stack, cancel).ConfigureAwait(false);
    }

    private async Task<NodeRecord> VerifyInputAsync(
        NodeKey key, NodeRecord input, long targetRevision, CancellationToken cancel)
    {
        if (input.Unknown)
        {
            if (!_inputResolvers.TryGetValue(key.Kind, out var resolver))
            {
                throw new InvalidOperationException($"no input resolver registered for unknown input '{key}'");
            }

            var (newValue, newHash) = await resolver(key, cancel).ConfigureAwait(false);
            lock (_stateGate)
            {
                var changed = newHash != input.Hash;
                input.Value = newValue;
                input.ValuePresent = true;
                input.Hash = newHash;
                input.Unknown = false;
                input.VerifiedAt = targetRevision;
                if (changed)
                {
                    input.ChangedAt = targetRevision;
                }

                return input;
            }
        }

        lock (_stateGate)
        {
            input.VerifiedAt = targetRevision;
            return input;
        }
    }

    private async Task<bool> AreDependenciesGreenAsync(
        NodeRecord node, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        foreach (var depId in node.Dependencies)
        {
            var depKey = _interner.GetKey(depId);
            var depRecord = await EvaluateInternalAsync(depKey, targetRevision, stack, cancel).ConfigureAwait(false);
            if (depRecord.ChangedAt > node.VerifiedAt)
            {
                return false;
            }
        }

        return true;
    }

    private async Task<NodeRecord> RunEvaluatorAsync(
        int id, NodeKey key, NodeRecord? previous, long targetRevision, ImmutableList<int> stack, CancellationToken cancel)
    {
        if (!_evaluators.TryGetValue(key.Kind, out var evaluator))
        {
            throw new InvalidOperationException($"no evaluator or input registered for node '{key}'");
        }

        Interlocked.Increment(ref _redEvaluations);
        var recordedDeps = new List<int>();
        var context = new RecordingContext(this, targetRevision, stack, recordedDeps);

        object? value = null;
        Exception? error = null;
        ContentHash hash;
        try
        {
            value = await evaluator(key, context, cancel).ConfigureAwait(false);
            hash = ContentHash.FromValue(value);
        }
        catch (Exception ex) when (ex is not CycleException and not OperationCanceledException)
        {
            error = ex;
            hash = ContentHash.FromString($"ERROR:{ex.GetType().FullName}:{ex.Message}");
        }

        return StoreEvaluatedRecord(id, previous, targetRevision, value, error, hash, recordedDeps);
    }

    private NodeRecord StoreEvaluatedRecord(
        int id, NodeRecord? previous, long targetRevision, object? value, Exception? error, ContentHash hash, List<int> recordedDeps)
    {
        lock (_stateGate)
        {
            var pruned = previous is not null && previous.Hash == hash && (previous.Error is null) == (error is null);
            if (pruned)
            {
                Interlocked.Increment(ref _prunedEvaluations);
            }

            var updated = new NodeRecord
            {
                Id = id,
                IsInput = false,
                Unknown = false,
                Value = value,
                ValuePresent = error is null,
                Error = error,
                Hash = hash,
                ChangedAt = pruned ? previous!.ChangedAt : targetRevision,
                VerifiedAt = targetRevision,
                Dependencies = TrackIncrementalState ? recordedDeps.ToArray() : [],
            };
            _nodes[id] = updated;
            return updated;
        }
    }

    private sealed class RecordingContext(
        GraphEngine engine, long targetRevision, ImmutableList<int> stack, List<int> recordedDeps) : IEvaluationContext
    {
        public ValueTask<TValue> GetAsync<TValue>(NodeKey key) => GetAsync<TValue>(key, CancellationToken.None);

        public async ValueTask<TValue> GetAsync<TValue>(NodeKey key, CancellationToken cancel)
        {
            var value = await GetAsync(key, cancel).ConfigureAwait(false);
            return value is null ? default! : (TValue)value;
        }

        public ValueTask<object?> GetAsync(NodeKey key) => GetAsync(key, CancellationToken.None);

        public async ValueTask<object?> GetAsync(NodeKey key, CancellationToken cancel)
        {
            var record = await engine.EvaluateInternalAsync(key, targetRevision, stack, cancel).ConfigureAwait(false);
            recordedDeps.Add(record.Id);
            if (record.Error is not null)
            {
                throw record.Error;
            }

            return record.Value;
        }
    }

    private sealed class NodeRecord
    {
        public required int Id { get; init; }
        public required bool IsInput { get; init; }
        public bool Unknown { get; set; }
        public object? Value { get; set; }
        public bool ValuePresent { get; set; }
        public Exception? Error { get; set; }
        public ContentHash Hash { get; set; }
        public long ChangedAt { get; set; }
        public long VerifiedAt { get; set; }
        public required int[] Dependencies { get; set; }
    }
}
