namespace Polar.DB
{
    /// <summary>
    /// Sequence storage format: [Int64 count][serialized payload...].
    /// fs.Position is an internal working cursor and is not restored by hot-path methods.
    /// AppendOffset is the authoritative logical tail.
    /// </summary>
    public class UniversalSequenceBase : IDisposable
    {
        private const long HeaderSize = 8L;
        private const int FixedWriteBufferBytes = 64 * 1024;

        protected PType tp_elem;
        protected Stream fs;
        internal Stream Media { get { return fs; } }
        public long AppendOffset => append_offset;

        private readonly BinaryReader br;
        private readonly BinaryWriter bw;
        protected int elem_size = -1;
        private long nelements;
        private long append_offset = HeaderSize;
        private bool disposed;
        private readonly string? _checkpointPath;
        private readonly string? _legacyStatePath;

        public UniversalSequenceBase(PType tp_el, Stream media)
            : this(tp_el, media, null, null)
        {
        }

        /// <summary>
        /// Opens a sequence using an optional checkpoint file. FileStream-backed sequences
        /// use an adjacent .state file automatically when no path is supplied.
        /// </summary>
        public UniversalSequenceBase(PType tp_el, Stream media, string? checkpointFilePath)
            : this(tp_el, media, checkpointFilePath, null)
        {
        }

        // Internal index sequences are already covered by their owner's index checkpoint.
        internal static UniversalSequenceBase OpenIndexSequence(PType type, Stream media) =>
            new(type, media, null, null, autoCheckpoint: false);

        internal UniversalSequenceBase(PType tp_el, Stream media, string? checkpointFilePath,
            string? legacyStatePath, bool autoCheckpoint = true)
        {
            tp_elem = tp_el ?? throw new ArgumentNullException(nameof(tp_el));
            fs = media ?? throw new ArgumentNullException(nameof(media));
            if (tp_elem.HasNoTail) elem_size = tp_elem.HeadSize;
            // Fixed-size streams need no checkpoint; internal index streams opt out.
            _checkpointPath = checkpointFilePath != null || (autoCheckpoint && elem_size <= 0)
                ? SequenceCheckpointStore.ResolvePath(fs, checkpointFilePath)
                : null;
            _legacyStatePath = legacyStatePath;
            br = new BinaryReader(fs);
            bw = new BinaryWriter(fs);

            if (fs.Length == 0)
            {
                Clear();
            }
            else if (!TryApplyCheckpoint())
            {
                RecoverFromExistingStream(rewriteHeader: true, strict: false);
            }
        }

        public void Clear()
        {
            fs.Position = 0L;
            fs.SetLength(0L);
            bw.Write(0L);
            nelements = 0L;
            append_offset = HeaderSize;
            fs.Position = append_offset;
            fs.Flush();
            SequenceCheckpointStore.Save(_checkpointPath, nelements, append_offset);
        }

        public void Flush()
        {
            fs.Position = 0L;
            bw.Write(nelements);
            fs.Position = append_offset;
            fs.Flush();
            SequenceCheckpointStore.Save(_checkpointPath, nelements, append_offset);
        }

        public void Close()
        {
            Dispose();
        }

        // Public Refresh retains strict recovery semantics for externally modified streams.
        public void Refresh()
        {
            if (fs.Length == 0L)
            {
                Clear();
                return;
            }
            RecoverFromExistingStream(rewriteHeader: true, strict: true);
        }

        // USequence refreshes its indexes independently; the physical sequence may use
        // its checkpoint without rescanning an otherwise unchanged multi-million-row file.
        internal void RefreshFromCheckpoint()
        {
            if (fs.Length == 0L)
            {
                Clear();
                return;
            }
            if (!TryApplyCheckpoint())
                RecoverFromExistingStream(rewriteHeader: true, strict: true);
        }

        /// <summary>
        /// Checks the stored header and complete record boundaries without modifying the file.
        /// Throws <see cref="InvalidDataException"/> if the physical sequence is inconsistent.
        /// </summary>
        public void ValidateStorageIntegrity()
        {
            long position = fs.Position;
            try
            {
                if (fs.Length < HeaderSize)
                    throw new InvalidDataException("UniversalSequenceBase header is truncated.");

                fs.Position = 0L;
                long declaredCount = br.ReadInt64();
                if (declaredCount < 0L)
                    throw new InvalidDataException("UniversalSequenceBase declared count is negative.");

                if (elem_size > 0)
                {
                    long expectedLength;
                    try
                    {
                        expectedLength = checked(HeaderSize + declaredCount * elem_size);
                    }
                    catch (OverflowException ex)
                    {
                        throw new InvalidDataException("UniversalSequenceBase element count overflows file length.", ex);
                    }

                    if (fs.Length != expectedLength)
                        throw new InvalidDataException("UniversalSequenceBase fixed-size payload length does not match declared count.");
                }
                else
                {
                    for (long index = 0L; index < declaredCount; index++)
                    {
                        if (fs.Position >= fs.Length)
                            throw new InvalidDataException("UniversalSequenceBase variable-size payload is truncated.");
                        try
                        {
                            ByteFlow.Skip(br, tp_elem);
                        }
                        catch (EndOfStreamException ex)
                        {
                            throw new InvalidDataException("UniversalSequenceBase variable-size payload is truncated.", ex);
                        }
                    }

                    if (fs.Position != fs.Length)
                        throw new InvalidDataException("UniversalSequenceBase has uncommitted trailing bytes.");
                }
            }
            finally
            {
                fs.Position = Math.Min(position, fs.Length);
            }
        }

        /// <summary>
        /// Loads a consistent physical sequence into memory without rewriting or truncating stored data.
        /// Use <see cref="RecoverConsistentState"/> to discard incomplete or uncommitted tails.
        /// </summary>
        public void ReloadStateFromStorage()
        {
            ValidateStorageIntegrity();
            fs.Position = 0L;
            nelements = br.ReadInt64();
            append_offset = fs.Length;
            fs.Position = append_offset;
        }

        /// <summary>
        /// Repairs the header and discards incomplete or uncommitted trailing data, if present.
        /// </summary>
        public void RecoverConsistentState()
        {
            if (fs.Length == 0L)
            {
                Clear();
                return;
            }

            RecoverFromExistingStream(rewriteHeader: true, strict: false);
        }

        public long Count() { return nelements; }

        public long ElementOffset(long ind)
        {
            if (elem_size <= 0)
                throw new InvalidOperationException("ElementOffset(index) is available only for fixed-size elements.");
            if (ind < 0 || ind >= nelements)
                throw new ArgumentOutOfRangeException(nameof(ind));

            return HeaderSize + ind * elem_size;
        }

        public long ElementOffset() { return append_offset; }

        public long SetElement(object v)
        {
            long pos = fs.Position;
            ByteFlow.Serialize(bw, v, tp_elem);
            if (pos == append_offset)
                append_offset = fs.Position;
            return pos;
        }

        public void SetElement(object v, long off)
        {
            SetTypedElementCore(tp_elem, v, off);
        }

        public void SetTypedElement(PType tp, object v, long off)
        {
            if (tp == null) throw new ArgumentNullException(nameof(tp));
            SetTypedElementCore(tp, v, off);
        }

        public long AppendElement(object v)
        {
            _ = v ?? throw new ArgumentNullException(nameof(v));

            long off = append_offset;
            if (fs.Position != off) fs.Position = off;
            ByteFlow.Serialize(bw, v, tp_elem);
            append_offset = fs.Position;
            nelements += 1L;
            return off;
        }

        public void ReplaceWithFixedInt32Array(int[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            EnsureFixedElementSize(sizeof(int), nameof(ReplaceWithFixedInt32Array));

            BeginFixedReplace(values.LongLength);
            if (values.Length > 0)
            {
                var buffer = new byte[FixedWriteBufferBytes];
                int valuesPerBuffer = buffer.Length / sizeof(int);
                int index = 0;
                while (index < values.Length)
                {
                    int count = Math.Min(valuesPerBuffer, values.Length - index);
                    for (int i = 0; i < count; i++)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(
                            buffer.AsSpan(i * sizeof(int), sizeof(int)),
                            values[index + i]);
                    }

                    fs.Write(buffer, 0, count * sizeof(int));
                    index += count;
                }
            }

            CompleteFixedReplace(values.LongLength, checked(values.LongLength * sizeof(int)));
        }

        public void ReplaceWithFixedInt64Array(long[] values)
        {
            if (values == null) throw new ArgumentNullException(nameof(values));
            EnsureFixedElementSize(sizeof(long), nameof(ReplaceWithFixedInt64Array));

            BeginFixedReplace(values.LongLength);
            if (values.Length > 0)
            {
                var buffer = new byte[FixedWriteBufferBytes];
                int valuesPerBuffer = buffer.Length / sizeof(long);
                int index = 0;
                while (index < values.Length)
                {
                    int count = Math.Min(valuesPerBuffer, values.Length - index);
                    for (int i = 0; i < count; i++)
                    {
                        System.Buffers.Binary.BinaryPrimitives.WriteInt64LittleEndian(
                            buffer.AsSpan(i * sizeof(long), sizeof(long)),
                            values[index + i]);
                    }

                    fs.Write(buffer, 0, count * sizeof(long));
                    index += count;
                }
            }

            CompleteFixedReplace(values.LongLength, checked(values.LongLength * sizeof(long)));
        }

        public object GetElement()
        {
            return ByteFlow.Deserialize(br, tp_elem);
        }

        public object GetElement(long off)
        {
            ValidateReadOffset(off);
            if (fs.Position != off) fs.Position = off;
            return GetElement();
        }

        public object GetTypedElement(PType tp, long off)
        {
            if (tp == null) throw new ArgumentNullException(nameof(tp));
            ValidateReadOffset(off);
            if (fs.Position != off) fs.Position = off;
            return ByteFlow.Deserialize(br, tp);
        }

        public object GetByIndex(long index)
        {
            if (elem_size <= 0)
                throw new InvalidOperationException("GetByIndex is available only for fixed-size elements.");
            if (index < 0 || index >= nelements)
                throw new IndexOutOfRangeException();

            return GetElement(ElementOffset(index));
        }

        /// <summary>
        /// Returns up to count physical elements starting at the zero-based ordinal.
        /// Fixed-size elements support direct access; variable-size elements require a prefix scan.
        /// Do not mutate the sequence while enumerating.
        /// </summary>
        public IEnumerable<object> GetPage(long start, long count)
        {
            PageRange.Validate(start, count);
            return EnumeratePhysicalPage(start, count).Select(pair => pair.Value);
        }

        internal IEnumerable<(long Offset, object Value)> EnumeratePhysicalPage(long start, long count)
        {
            long available = Count();
            if (count == 0 || start >= available) yield break;
            long remaining = Math.Min(count, available - start);
            long offset = HeaderSize;
            if (elem_size > 0)
                offset = ElementOffset(start);
            else
            {
                fs.Position = HeaderSize;
                for (long i = 0; i < start; i++)
                    ByteFlow.Skip(br, tp_elem);
                offset = fs.Position;
            }

            while (remaining-- > 0)
            {
                long current = offset;
                object value = GetElement(current);
                // Save the next offset before yielding: other readers may move the stream.
                offset = fs.Position;
                yield return (current, value);
            }
        }

        public IEnumerable<object> ElementValues()
        {
            fs.Position = HeaderSize;
            for (long i = 0; i < Count(); i++)
            {
                yield return GetElement();
            }
        }

        public IEnumerable<object> ElementValues(long offset, long number)
        {
            ValidateRange(offset, number);
            if (fs.Position != offset) fs.Position = offset;
            for (long i = 0; i < number; i++)
            {
                yield return GetElement();
            }
        }

        public void Scan(Func<long, object, bool> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            if (nelements == 0L) return;

            fs.Position = HeaderSize;
            for (long ii = 0; ii < nelements; ii++)
            {
                long off = fs.Position;
                object pobject = GetElement();
                if (!handler(off, pobject)) break;
            }
        }

        public void Scan(long offset, long number, Func<long, object, bool> handler)
        {
            if (handler == null) throw new ArgumentNullException(nameof(handler));
            ValidateRange(offset, number);
            if (fs.Position != offset) fs.Position = offset;

            for (long i = 0; i < number; i++)
            {
                long off = fs.Position;
                object pobject = GetElement();
                if (!handler(off, pobject)) break;
            }
        }

        internal OffsetValueEnumerable OffsetValuePairs() =>
            new(this, HeaderSize, number: 0L, bounded: false);

        internal OffsetValueEnumerable OffsetValuePairs(long offset, long number) =>
            new(this, offset, number, bounded: true);

        internal readonly struct OffsetValueEnumerable
        {
            private readonly UniversalSequenceBase _sequence;
            private readonly long _offset;
            private readonly long _number;
            private readonly bool _bounded;

            internal OffsetValueEnumerable(
                UniversalSequenceBase sequence,
                long offset,
                long number,
                bool bounded)
            {
                _sequence = sequence;
                _offset = offset;
                _number = number;
                _bounded = bounded;
            }

            public OffsetValueEnumerator GetEnumerator()
            {
                if (_bounded)
                    _sequence.ValidateRange(_offset, _number);

                if (_sequence.fs.Position != _offset)
                    _sequence.fs.Position = _offset;

                return new OffsetValueEnumerator(_sequence, _number, _bounded);
            }
        }

        internal struct OffsetValueEnumerator
        {
            private readonly UniversalSequenceBase _sequence;
            private readonly bool _bounded;
            private long _remaining;
            private long _index;
            private (long Offset, object Value) _current;

            internal OffsetValueEnumerator(
                UniversalSequenceBase sequence,
                long number,
                bool bounded)
            {
                _sequence = sequence;
                _bounded = bounded;
                _remaining = number;
                _index = 0L;
                _current = (0L, null!);
            }

            public (long Offset, object Value) Current => _current;

            public bool MoveNext()
            {
                if (_bounded)
                {
                    if (_remaining <= 0L) return false;
                }
                else if (_index >= _sequence.Count())
                {
                    return false;
                }

                long off = _sequence.fs.Position;
                object value = _sequence.GetElement();
                _current = (off, value);

                if (_bounded) _remaining--;
                else _index++;

                return true;
            }
        }

        [Obsolete("Use Scan(Func<long, object, bool>) for allocation-free traversal.")]
        public IEnumerable<Tuple<long, object>> ElementOffsetValuePairs()
        {
            fs.Position = HeaderSize;
            for (long i = 0; i < Count(); i++)
            {
                long off = fs.Position;
                object pobject = GetElement();
                yield return new Tuple<long, object>(off, pobject);
            }
        }

        [Obsolete("Use Scan(long, long, Func<long, object, bool>) for allocation-free range traversal.")]
        public IEnumerable<Tuple<long, object>> ElementOffsetValuePairs(long offset, long number)
        {
            ValidateRange(offset, number);
            fs.Position = offset;
            for (long i = 0; i < number; i++)
            {
                long off = fs.Position;
                object pobject = GetElement();
                yield return new Tuple<long, object>(off, pobject);
            }
        }

        public void Sort32(Func<object, int> keyFun)
        {
            if (keyFun == null) throw new ArgumentNullException(nameof(keyFun));
            if (!tp_elem.HasNoTail) throw new InvalidOperationException("Sort32 is available only for fixed-size elements.");
            S32(0, Count(), keyFun);
        }

        private void S32(long start, long numb, Func<object, int> keyFun)
        {
            int[] keys = new int[numb];
            object[] records = new object[numb];
            long pos = start;
            Scan((off, obj) =>
            {
                keys[pos] = keyFun(obj);
                records[pos] = obj;
                pos++;
                return true;
            });
            Array.Sort(keys, records);
            Clear();
            for (long ii = 0; ii < keys.LongLength; ii++)
            {
                AppendElement(records[ii]);
            }
            Flush();
        }

        public void Sort64(Func<object, long> keyFun)
        {
            if (keyFun == null) throw new ArgumentNullException(nameof(keyFun));
            if (!tp_elem.HasNoTail) throw new InvalidOperationException("Sort64 is available only for fixed-size elements.");
            S64(0, Count(), keyFun);
        }

        private void S64(long start, long numb, Func<object, long> keyFun)
        {
            long[] keys = new long[numb];
            object[] records = new object[numb];
            long pos = start;
            Scan((off, obj) =>
            {
                keys[pos] = keyFun(obj);
                records[pos] = obj;
                pos++;
                return true;
            });
            Array.Sort(keys, records);
            Clear();
            for (long ii = 0; ii < keys.LongLength; ii++)
            {
                AppendElement(records[ii]);
            }
            Flush();
        }

        private bool TryApplyCheckpoint()
        {
            if (SequenceCheckpointStore.TryRead(_checkpointPath, out long count, out long tail) &&
                TryUseCheckpoint(count, tail))
                return true;

            // Migrates old USequence state.bin without requiring the caller to interpret it.
            // An outdated index checkpoint will fail the physical-file checks and be scanned.
            return SequenceCheckpointStore.TryReadLegacy(_legacyStatePath, out count, out tail) &&
                TryUseCheckpoint(count, tail);
        }

        private bool TryUseCheckpoint(long count, long tail)
        {
            if (count < 0L || tail < HeaderSize || fs.Length != tail)
                return false;

            fs.Position = 0L;
            long declaredCount = br.ReadInt64();
            if (declaredCount != count)
                return false;

            if (elem_size > 0)
            {
                try
                {
                    if (checked(HeaderSize + count * elem_size) != tail)
                        return false;
                }
                catch (OverflowException)
                {
                    return false;
                }
            }

            nelements = count;
            append_offset = tail;
            fs.Position = tail;
            return true;
        }

        private void BeginFixedReplace(long count)
        {
            fs.Position = 0L;
            fs.SetLength(0L);
            bw.Write(count);
        }

        private void CompleteFixedReplace(long count, long payloadBytes)
        {
            nelements = count;
            append_offset = checked(HeaderSize + payloadBytes);
            fs.Position = append_offset;
            fs.Flush();
        }

        private void EnsureFixedElementSize(int expected, string method)
        {
            if (elem_size != expected)
                throw new InvalidOperationException(method + " requires fixed element size " + expected + ".");
        }

        private void SetTypedElementCore(PType tp, object v, long off)
        {
            if (off < HeaderSize || off > append_offset)
                throw new ArgumentOutOfRangeException(nameof(off));

            long originalAppendOffset = append_offset;
            long originalLength = fs.Length;
            long originalCount = nelements;
            byte[]? originalBytes = null;

            if (off < originalAppendOffset)
            {
                long bytesToSave = originalAppendOffset - off;
                if (bytesToSave > int.MaxValue)
                    throw new InvalidOperationException("Rollback buffer is too large.");

                originalBytes = new byte[bytesToSave];
                if (fs.Position != off) fs.Position = off;
                int read = fs.Read(originalBytes, 0, originalBytes.Length);
                if (read != originalBytes.Length)
                    throw new InvalidDataException("Cannot snapshot existing element bytes for rollback.");
            }

            try
            {
                if (fs.Position != off) fs.Position = off;
                ByteFlow.Serialize(bw, v, tp);

                if (off == originalAppendOffset)
                {
                    append_offset = fs.Position;
                }
                else if (fs.Position > originalAppendOffset)
                {
                    throw new InvalidOperationException("SetElement crossed the logical end of sequence.");
                }
            }
            catch
            {
                if (originalBytes != null)
                {
                    if (fs.Position != off) fs.Position = off;
                    fs.Write(originalBytes, 0, originalBytes.Length);
                }
                fs.SetLength(originalLength);
                append_offset = originalAppendOffset;
                nelements = originalCount;
                fs.Position = Math.Min(append_offset, fs.Length);
                fs.Flush();
                throw;
            }
        }

        private void ValidateReadOffset(long off)
        {
            if (off < HeaderSize || off >= append_offset)
                throw new ArgumentOutOfRangeException(nameof(off));
        }

        private void ValidateRange(long offset, long number)
        {
            if (offset < HeaderSize || offset > append_offset)
                throw new ArgumentOutOfRangeException(nameof(offset));
            if (number < 0)
                throw new ArgumentOutOfRangeException(nameof(number));

            if (elem_size > 0)
            {
                checked
                {
                    long end = offset + number * elem_size;
                    if (end > append_offset)
                        throw new ArgumentOutOfRangeException(nameof(number));
                }
            }
        }

        private void RecoverFromExistingStream(bool rewriteHeader, bool strict)
        {
            if (fs.Length < HeaderSize)
                throw new InvalidDataException("UniversalSequenceBase header is truncated.");

            fs.Position = 0L;
            long declaredCount = br.ReadInt64();
            if (declaredCount < 0)
                throw new InvalidDataException("UniversalSequenceBase declared count is negative.");

            if (elem_size > 0)
                RecoverFixedSize(declaredCount, rewriteHeader, strict);
            else
                RecoverVariableSize(declaredCount, rewriteHeader, strict);
        }

        private void RecoverFixedSize(long declaredCount, bool rewriteHeader, bool strict)
        {
            long payloadBytes = fs.Length - HeaderSize;
            if (payloadBytes < 0)
                throw new InvalidDataException("UniversalSequenceBase payload is truncated.");

            if (payloadBytes % elem_size != 0)
            {
                if (strict)
                    throw new InvalidDataException("UniversalSequenceBase fixed-size payload length does not match declared count.");
            }

            long physicalCount = payloadBytes / elem_size;
            if (strict && physicalCount != declaredCount)
                throw new InvalidDataException("UniversalSequenceBase fixed-size payload length does not match declared count.");

            nelements = strict ? declaredCount : Math.Min(declaredCount, physicalCount);
            append_offset = HeaderSize + nelements * elem_size;

            if (fs.Length != append_offset)
                fs.SetLength(append_offset);

            if (rewriteHeader)
                Flush();
            else if (fs.Position != append_offset)
                fs.Position = append_offset;
        }

        private void RecoverVariableSize(long declaredCount, bool rewriteHeader, bool strict)
        {
            fs.Position = HeaderSize;
            long count = 0L;
            long logicalEnd = HeaderSize;

            while (count < declaredCount)
            {
                long off = fs.Position;
                if (off >= fs.Length)
                {
                    if (strict)
                        throw new InvalidDataException("UniversalSequenceBase variable-size payload is truncated.");
                    break;
                }

                try
                {
                    ByteFlow.Skip(br, tp_elem);
                }
                catch (EndOfStreamException ex)
                {
                    if (strict)
                        throw new InvalidDataException("UniversalSequenceBase variable-size payload is truncated.", ex);
                    if (fs.Position != off) fs.Position = off;
                    break;
                }

                logicalEnd = fs.Position;
                count++;
            }

            if (strict && count != declaredCount)
                throw new InvalidDataException("UniversalSequenceBase variable-size payload is truncated.");

            nelements = count;
            append_offset = logicalEnd;

            if (fs.Length != append_offset)
                fs.SetLength(append_offset);

            if (rewriteHeader)
                Flush();
            else if (fs.Position != append_offset)
                fs.Position = append_offset;
        }

        public void Dispose()
        {
            Dispose(true);
            GC.SuppressFinalize(this);
        }

        protected virtual void Dispose(bool disposing)
        {
            if (!disposing || disposed) return;
            Flush();
            bw.Dispose();
            br.Dispose();
            disposed = true;
        }
    }
}
