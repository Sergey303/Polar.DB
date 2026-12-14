using System.Linq.Expressions;
using Polar.DB;
using Polar.DB.ExternalKey;

namespace Polar.Universal
{
    public class USequence : IDisposable
    {
        private const int StateMetadataMagic = 0x50444231; // PDB1
        private const int StateMetadataVersion = 1;
        private const int StateFlagPrimarySnapshotBuilt = 1;

        private readonly UniversalSequenceBase sequence;
        internal Func<object, bool> isEmpty;
        private readonly UKeyIndex primaryKeyIndex;
        private IPrimaryKeyAccessor? _primaryKeyAccessor;
        internal bool ElementChanged(IComparable key) => primaryKeyIndex.ElementChanged(key);
        internal long LogicalTail => sequence.AppendOffset;
        internal long[] StalePrimarySnapshotOffsets => primaryKeyIndex.GetStaleOffsetsSnapshot();

        internal bool TryGetLiveOffset(IComparable key, out long offset)
        {
            if (!primaryKeyIndex.TryGetExactlyOneOffsetByKey(key, out offset)) return false;
            return IsOriginalAndNotEmpty(GetByOffset(offset), offset);
        }

        // For derived checkpoints. Count is physical; emit only current rows. Call under the owning table gate.
        internal bool TryScanCurrentTail(long tail, long count, Func<long, object, bool> handler)
        {
            if (tail < 8 || tail > LogicalTail || count < 0 || count > sequence.Count())
                return false;
            if (count == 0) return tail == LogicalTail;
            try
            {
                long visited = 0;
                foreach (var pair in sequence.OffsetValuePairs(tail, count))
                {
                    if (IsOriginalAndNotEmpty(pair.Value, pair.Offset) && !handler(pair.Offset, pair.Value))
                        return false;
                    visited++;
                }
                return visited == count && sequence.Media.Position == LogicalTail;
            }
            catch (ArgumentOutOfRangeException) { return false; }
            catch (EndOfStreamException) { return false; }
            catch (InvalidDataException) { return false; }
        }

        internal IEnumerable<KeyValuePair<IComparable, long>> DynamicOffsets => primaryKeyIndex.DynamicOffsets;
        internal bool TryGetSnapshotRow(IComparable key, out object value, out long offset) =>
            primaryKeyIndex.TryGetSnapshotRow(key, out value, out offset);
        public IUIndex[] uindexes { get; set; } = Array.Empty<IUIndex>();
        private readonly bool optimise;
        private readonly string? stateFileName;
        private BuildEntry[]? loadedPrimaryBuildEntries;
        private PersistedState? loadedIndexState;
        private bool indexesReloaded;
        private bool disposed;

        public USequence(PType tp_el, string? stateFileName, Func<Stream> streamGen,
            Func<object, bool> isEmpty, bool optimise = true)
        {
            this.isEmpty = isEmpty ?? throw new ArgumentNullException(nameof(isEmpty));
            this.optimise = optimise;
            this.stateFileName = stateFileName;

            sequence = new UniversalSequenceBase(tp_el, streamGen(),
                checkpointFilePath: null, legacyStatePath: stateFileName);
            primaryKeyIndex = new UKeyIndex(streamGen, this, optimise);
        }

        [Obsolete("Use the USequence constructor without primary-key delegates and call SetPrimaryKey<TKey>.")]
        public USequence(PType tp_el, string? stateFileName, Func<Stream> streamGen, Func<object, bool> isEmpty,
            Func<object, IComparable> keyFunc, Func<IComparable, int> hashOfKey, bool optimise = true)
            : this(tp_el, stateFileName, streamGen, isEmpty, optimise)
        {
            ConfigurePrimaryKey(new DelegatePrimaryKeyAccessor(keyFunc, hashOfKey));
        }

        public void SetPrimaryKey<TKey>(
            Expression<Func<object, TKey>> keyExpression,
            Func<TKey, int>? hashOfKey = null)
            where TKey : IComparable, IComparable<TKey>, IEquatable<TKey>
        {
            if (_primaryKeyAccessor != null)
                throw new InvalidOperationException("Primary key is already configured for this sequence.");

            ConfigurePrimaryKey(new TypedPrimaryKeyAccessor<TKey>(keyExpression, hashOfKey));
        }

        private IPrimaryKeyAccessor PrimaryKeyAccessor =>
            _primaryKeyAccessor ?? throw new InvalidOperationException(
                "Primary key is not configured. Call SetPrimaryKey before using primary-key operations.");

        internal IComparable GetPrimaryKey(object value) => PrimaryKeyAccessor.GetKey(value);

        private void ConfigurePrimaryKey(IPrimaryKeyAccessor accessor)
        {
            _primaryKeyAccessor = accessor ?? throw new ArgumentNullException(nameof(accessor));
            primaryKeyIndex.SetPrimaryKeyAccessor(accessor);
        }

        // Retained for callers using the historical combined recovery API.
        public void RestoreDynamic()
        {
            ReloadIndexesFromStorage();
            RebuildIndexesFromSequence();
        }

        public void Clear()
        {
            sequence.Clear();
            primaryKeyIndex.Clear();
            loadedPrimaryBuildEntries = null;
            loadedIndexState = null;
            indexesReloaded = false;
            if (uindexes != null) foreach (var ui in uindexes) ui.Clear();
        }

        internal void FlushDurableData()
        {
            sequence.Flush();
            if (sequence.Media is FileStream file) file.Flush(true);
            else throw new InvalidOperationException("Durable batch requires a file-backed sequence.");
        }

        public void Flush()
        {
            sequence.Flush();
            primaryKeyIndex.Flush();
            if (uindexes != null) foreach (var ui in uindexes) ui.Flush();
        }

        public void Close()
        {
            if (disposed) return;
            sequence.Close();
            primaryKeyIndex.Close();
            if (uindexes != null) foreach (var ui in uindexes) ui.Close();
            disposed = true;
        }

        // Retained for callers expecting recovery followed by automatic rebuild on failure.
        public void Refresh() => Refresh(null);

        /// <summary>
        /// Refreshes as usual; the optional observer records exclusive sequential stage
        /// durations in milliseconds. It is for diagnostics, not for the lookup hot path.
        /// </summary>
        public void Refresh(Action<string, double>? observeStage)
        {
            MeasureRefreshStage(observeStage, "refresh-flush", () => sequence.Flush());
            ReloadIndexesFromStorage(observeStage);
            bool replaySucceeded = false;
            MeasureRefreshStage(observeStage, "refresh-try-replay", () =>
                replaySucceeded = TrySynchronizeIndexesWithSequence());
            if (!replaySucceeded)
                MeasureRefreshStage(observeStage, "refresh-fallback-rebuild", RebuildIndexesFromSequence);
        }

        /// <summary>
        /// Reloads persisted index snapshots, without replaying new records or rebuilding indexes.
        /// Call TrySynchronizeIndexesWithSequence and rebuild when it returns false.
        /// </summary>
        public void ReloadIndexesFromStorage() => ReloadIndexesFromStorage(null);

        private void ReloadIndexesFromStorage(Action<string, double>? observeStage)
        {
            EnsurePrimaryKeyConfigured();

            MeasureRefreshStage(observeStage, "refresh-metadata", () =>
                loadedIndexState = TryReadState(out var stored) ? stored : null);
            indexesReloaded = false;
            MeasureRefreshStage(observeStage, "refresh-sequence-checkpoint", () =>
                sequence.RefreshFromCheckpoint());
            MeasureRefreshStage(observeStage, "refresh-primary", () =>
                primaryKeyIndex.Refresh(
                    loadedIndexState?.PrimarySnapshotBuilt ?? false,
                    loadedIndexState?.StaleOffsets,
                    loadedIndexState?.HasExtendedMetadata ?? false));
            loadedPrimaryBuildEntries = null;
            if (uindexes != null)
                for (var i = 0; i < uindexes.Length; i++)
                {
                    var index = uindexes[i];
                    MeasureRefreshStage(observeStage, "refresh-external-" + i, index.Refresh);
                }
            indexesReloaded = true;
        }

        private static void MeasureRefreshStage(
            Action<string, double>? observer, string stage, Action operation)
        {
            if (observer == null)
            {
                operation();
                return;
            }

            long started = System.Diagnostics.Stopwatch.GetTimestamp();
            operation();
            observer(stage, (System.Diagnostics.Stopwatch.GetTimestamp() - started) * 1000.0 / System.Diagnostics.Stopwatch.Frequency);
        }

        /// <summary>
        /// Replays records after the persisted index checkpoint.
        /// Returns false if no valid checkpoint can be replayed; rebuild the indexes in that case.
        /// </summary>
        public bool TrySynchronizeIndexesWithSequence()
        {
            if (!indexesReloaded)
                return false;

            indexesReloaded = false;
            PersistedState? state = loadedIndexState;
            loadedIndexState = null;
            return state != null && TryReplayDynamicTailFromState(state);
        }

        private bool TryReplayDynamicTailFromState(PersistedState state)
        {
            if (!state.HasExtendedMetadata || !state.PrimarySnapshotBuilt)
                return false;

            long currentCount = sequence.Count();
            if (state.Count == currentCount)
            {
                if (state.AppendOffset != sequence.ElementOffset()) return false;
                // A complete checkpoint represents the same logical rows as the snapshot.
                MarkOrderedSnapshots(state.Count, state.AppendOffset);
                return true;
            }

            try
            {
                long replayCount = currentCount - state.Count;
                if (replayCount < 0L) return false;

                MarkOrderedSnapshots(state.Count, state.AppendOffset);
                long replayed = 0L;
                foreach (var pair in sequence.OffsetValuePairs(state.AppendOffset, replayCount))
                {
                    primaryKeyIndex.OnAppendElement(pair.Value, pair.Offset);
                    if (uindexes != null) foreach (var uind in uindexes) uind.OnAppendElement(pair.Value, pair.Offset);
                    replayed++;
                }

                return replayed == replayCount && sequence.Media.Position == sequence.ElementOffset();
            }
            catch (ArgumentOutOfRangeException)
            {
                return false;
            }
            catch (EndOfStreamException)
            {
                return false;
            }
            catch (InvalidDataException)
            {
                return false;
            }
        }

        private void MarkOrderedSnapshots(long count, long tail)
        {
            if (uindexes != null)
                foreach (var index in uindexes)
                    if (index is UIndex ordered) ordered.MarkSnapshotRanksCurrent(count, tail);
        }

        private bool TryReadState(out PersistedState state)
        {
            if (!TryReadStateFile(stateFileName, out state))
                return false;

            long currentCount = sequence.Count();
            long logicalTail = sequence.ElementOffset();

            if (state.Count < 0L || state.Count > currentCount)
                return false;
            if (state.AppendOffset < 8L || state.AppendOffset > logicalTail)
                return false;
            if (state.Count == 0L && state.AppendOffset != 8L)
                return false;
            if (state.Count == currentCount && state.AppendOffset != logicalTail)
                return false;
            if (state.Count < currentCount && state.AppendOffset >= logicalTail)
                return false;

            if (state.HasExtendedMetadata)
            {
                if (state.StaleOffsets.LongLength > state.Count)
                    return false;
                foreach (var offset in state.StaleOffsets)
                {
                    if (offset < 8L || offset >= state.AppendOffset)
                        return false;
                }
            }

            return true;
        }

        public void Load(IEnumerable<object> flow)
        {
            EnsurePrimaryKeyConfigured();
            Clear();
            var loadedEntries = flow is ICollection<object> collection
                ? new List<BuildEntry>(collection.Count)
                : new List<BuildEntry>();

            var primaryKey = PrimaryKeyAccessor;
            foreach (var element in flow)
            {
                if (isEmpty(element)) continue;

                var offset = sequence.AppendElement(element);
                loadedEntries.Add(new BuildEntry(
                    primaryKey.HashValue(element),
                    offset,
                    isEmpty: false));
            }

            loadedPrimaryBuildEntries = loadedEntries.Count == 0
                ? Array.Empty<BuildEntry>()
                : loadedEntries.ToArray();

            Flush();
            SaveState();
        }

        private void SaveState()
        {
            if (stateFileName == null) return;

            var parent = Path.GetDirectoryName(stateFileName);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);

            var staleOffsets = primaryKeyIndex.HasBuiltSnapshot
                ? primaryKeyIndex.GetStaleOffsetsSnapshot()
                : Array.Empty<long>();
            Array.Sort(staleOffsets);

            using var statefile = new FileStream(
                stateFileName,
                FileMode.Create,
                FileAccess.Write,
                FileShare.ReadWrite);
            using var writer = new BinaryWriter(statefile);
            writer.Write(sequence.Count());
            writer.Write(sequence.ElementOffset());
            writer.Write(StateMetadataMagic);
            writer.Write(StateMetadataVersion);
            writer.Write(primaryKeyIndex.HasBuiltSnapshot ? StateFlagPrimarySnapshotBuilt : 0);
            writer.Write((long)staleOffsets.LongLength);
            foreach (var offset in staleOffsets) writer.Write(offset);
            writer.Flush();
            statefile.Flush();
        }

        private static bool TryReadStateFile(string? fileName, out PersistedState state)
        {
            state = PersistedState.Empty;
            if (fileName == null || !File.Exists(fileName))
                return false;

            try
            {
                using var statefile = new FileStream(
                    fileName,
                    FileMode.Open,
                    FileAccess.Read,
                    FileShare.ReadWrite);
                if (statefile.Length < sizeof(long) * 2)
                    return false;

                using var reader = new BinaryReader(statefile);
                var count = reader.ReadInt64();
                var appendOffset = reader.ReadInt64();
                state = new PersistedState(count, appendOffset, false, false, Array.Empty<long>());

                if (statefile.Length - statefile.Position < sizeof(int) * 3 + sizeof(long))
                    return true;

                var magic = reader.ReadInt32();
                var version = reader.ReadInt32();
                var flags = reader.ReadInt32();
                var staleCount = reader.ReadInt64();
                if (magic != StateMetadataMagic || version != StateMetadataVersion ||
                    staleCount < 0L || staleCount > int.MaxValue)
                    return true;

                var requiredBytes = checked(staleCount * sizeof(long));
                if (statefile.Length - statefile.Position < requiredBytes)
                    return true;

                var staleOffsets = new long[(int)staleCount];
                for (var i = 0; i < staleOffsets.Length; i++)
                    staleOffsets[i] = reader.ReadInt64();

                state = new PersistedState(
                    count,
                    appendOffset,
                    true,
                    (flags & StateFlagPrimarySnapshotBuilt) != 0,
                    staleOffsets);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (OverflowException)
            {
                return false;
            }
        }

        private void EnsurePrimaryKeyConfigured()
        {
            _ = PrimaryKeyAccessor;
        }

        internal bool IsEmpty(object element) => isEmpty(element);

        internal void ScanPhysical(Func<long, object, bool> handler)
        {
            sequence.Scan(handler);
        }

        internal bool IsOriginalAndNotEmpty(object element, long off)
        {
            EnsurePrimaryKeyConfigured();
            return primaryKeyIndex.IsOriginal(GetPrimaryKey(element), off) && !isEmpty(element);
        }

        /// <summary>
        /// Returns up to count current rows in physical order, skipping start current rows.
        /// Superseded and deleted rows do not occupy logical positions.
        /// Do not mutate the sequence during enumeration.
        /// </summary>
        public IEnumerable<object> GetPage(long start, long count)
        {
            PageRange.Validate(start, count);
            return PageRange.Take(EnumerateCurrentRows(), start, count);
        }

        private IEnumerable<object> EnumerateCurrentRows()
        {
            foreach (var pair in sequence.EnumeratePhysicalPage(0, sequence.Count()))
                if (IsOriginalAndNotEmpty(pair.Value, pair.Offset))
                    yield return pair.Value;
        }

        public IEnumerable<object> ElementValues()
        {
            foreach (var pair in sequence.OffsetValuePairs())
            {
                if (IsOriginalAndNotEmpty(pair.Value, pair.Offset))
                    yield return pair.Value;
            }
        }

        public void Scan(Func<long, object, bool> handler)
        {
            sequence.Scan((off, ob) =>
            {
                if (IsOriginalAndNotEmpty(ob, off))
                {
                    bool ok = handler(off, ob);
                    return ok;
                }
                return true;
            });
        }

        public void AppendElement(object element)
        {
            EnsurePrimaryKeyConfigured();
            loadedPrimaryBuildEntries = null;
            loadedIndexState = null;
            indexesReloaded = false;
            long off = sequence.AppendElement(element);
            primaryKeyIndex.OnAppendElement(element, off);
            if (uindexes != null) foreach (var uind in uindexes) uind.OnAppendElement(element, off);
        }

        public void CorrectOnAppendElement(long off)
        {
            EnsurePrimaryKeyConfigured();
            loadedPrimaryBuildEntries = null;
            loadedIndexState = null;
            indexesReloaded = false;
            object element = sequence.GetElement(off);
            primaryKeyIndex.OnAppendElement(element, off);
            if (uindexes != null) foreach (var uind in uindexes) uind.OnAppendElement(element, off);
        }

        public object? GetByKey(IComparable keysample)
        {
            EnsurePrimaryKeyConfigured();
            return primaryKeyIndex.GetByKey(keysample);
        }

        internal object GetByOffset(long off)
        {
            var position = sequence.Media.Position;
            try
            {
                return sequence.GetElement(off);
            }
            finally
            {
                sequence.Media.Position = Math.Min(position, sequence.Media.Length);
            }
        }

        public IEnumerable<object> GetAllByValue(int nom, IComparable value,
            Func<object, IEnumerable<IComparable>> keysFunc, bool ignorecase = false)
        {
            if (uindexes[nom] is SVectorIndex sind)
            {
                return sind.GetAllByValue((string)value)
                    .Where(obof => IsOriginalAndNotEmpty(obof.obj, obof.off))
                    .Select(obof => obof.obj);
            }
            if (uindexes[nom] is IExternalKeyIndex external) return external.GetManyByValue(value);
            if (uindexes[nom] is UVectorIndex uind)
            {
                return uind.GetAllByValue(value)
                    .Where(obof => IsOriginalAndNotEmpty(obof.obj, obof.off))
                    .Select(obof => obof.obj);
            }
            if (uindexes[nom] is UVecIndex uvind)
            {
                return uvind.GetAllByValue(value)
                    .Where(obof => keysFunc(obof.obj)
                        .Select(w => ignorecase ? ((string)w).ToUpper() : w)
                        .Any(w => w.CompareTo(value) == 0))
                    .Where(obof => IsOriginalAndNotEmpty(obof.obj, obof.off))
                    .Select(obof => obof.obj)
                    .ToArray();
            }
            throw new Exception("93394");
        }

        /// <summary>
        /// Enumerates current rows ordered by the specified non-hashed UIndex.
        /// Do not mutate the sequence or index during enumeration.
        /// </summary>
        public IEnumerable<object> GetAllOrdered(int nom) => GetOrderedIndex(nom).GetAllOrdered();

        /// <summary>
        /// Returns a page of current rows in the specified non-hashed index order.
        /// The zero-based start counts only visible applicable rows.
        /// </summary>
        public IEnumerable<object> GetOrderedPage(int nom, long start, long count) =>
            GetOrderedIndex(nom).GetPage(start, count);

        private UIndex GetOrderedIndex(int nom)
        {
            if (nom < 0 || nom >= uindexes.Length)
                throw new ArgumentOutOfRangeException(nameof(nom));
            if (uindexes[nom] is not UIndex index)
                throw new NotSupportedException("Ordered traversal requires a UIndex without hashing.");

            return index;
        }

        public IEnumerable<object> GetAllBySample(int nom, object osample)
        {
            if (uindexes[nom] is UIndex uind)
            {
                return uind.GetAllBySample(osample)
                    .Where(obof => IsOriginalAndNotEmpty(obof.obj, obof.off))
                    .Select(obof => obof.obj);
            }
            throw new Exception("93394");
        }

        public IEnumerable<object> GetAllByLike(int nom, object sample)
        {
            var uind = uindexes[nom];
            if (uind is SVectorIndex sVectorIndex)
            {
                return sVectorIndex.GetAllByLike((string)sample)
                    .Where(obof => IsOriginalAndNotEmpty(obof.obj, obof.off))
                    .Select(obof => obof.obj);
            }
            throw new NotImplementedException("Err: 292121");
        }

        // Retained for callers using the historical build API.
        public void Build() => RebuildIndexesFromSequence();

        /// <summary>Rebuilds primary and secondary indexes from the authoritative sequence.</summary>
        public void RebuildIndexesFromSequence()
        {
            EnsurePrimaryKeyConfigured();
            sequence.Flush();
            loadedIndexState = null;
            indexesReloaded = false;

            var loadedEntries = loadedPrimaryBuildEntries;
            if (loadedEntries != null)
            {
                primaryKeyIndex.BuildFromLoadedEntries(loadedEntries, loadedEntries.Length);
                loadedPrimaryBuildEntries = null;
            }
            else
            {
                primaryKeyIndex.Build();
            }

            foreach (var ind in uindexes) ind.Build();

            primaryKeyIndex.Flush();
            foreach (var ind in uindexes) ind.Flush();
            SaveState();
        }

        public UIndexBuildProfile LastPrimaryBuildProfile => primaryKeyIndex.LastBuildProfile;

        public long Count() => sequence.Count();

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || disposed) return;
            Flush();
            sequence.Dispose();
            primaryKeyIndex.Dispose();
            if (uindexes != null) foreach (var ui in uindexes) ui.Dispose();
            disposed = true;
        }

        private sealed class PersistedState
        {
            internal static readonly PersistedState Empty =
                new(0L, 8L, false, false, Array.Empty<long>());

            internal PersistedState(
                long count,
                long appendOffset,
                bool hasExtendedMetadata,
                bool primarySnapshotBuilt,
                long[] staleOffsets)
            {
                Count = count;
                AppendOffset = appendOffset;
                HasExtendedMetadata = hasExtendedMetadata;
                PrimarySnapshotBuilt = primarySnapshotBuilt;
                StaleOffsets = staleOffsets;
            }

            internal long Count { get; }
            internal long AppendOffset { get; }
            internal bool HasExtendedMetadata { get; }
            internal bool PrimarySnapshotBuilt { get; }
            internal long[] StaleOffsets { get; }
        }
    }
}
