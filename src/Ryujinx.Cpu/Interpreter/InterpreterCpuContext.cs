using ARMeilleure.Memory;
using System;
using System.Runtime.CompilerServices;
using System.Threading;

namespace Ryujinx.Cpu.Interpreter
{
    /// <summary>
    /// Striped process-wide synchronization &amp; exclusive reservation monitor for
    /// AArch64 <c>LDXR/STXR/LDAXR/STLXR/CLREX</c> and ARMv8.1 LSE atomic instructions.
    /// Uses pure host locks on cache-line stripes (64 bytes) — zero executable code.
    /// </summary>
    public sealed class ExclusiveMonitor
    {
        private const int StripeCount = 256;
        private const int StripeMask = StripeCount - 1;

        private readonly object[] _locks = new object[StripeCount];
        private readonly ulong[] _versions = new ulong[StripeCount];

        public ExclusiveMonitor()
        {
            for (int i = 0; i < StripeCount; i++)
            {
                _locks[i] = new object();
            }
        }

        public object GetStripeLock(ulong va, out int stripe)
        {
            stripe = (int)((va >> 6) & StripeMask);
            return _locks[stripe];
        }

        public ulong RecordExclusiveLoad(ulong va)
        {
            int stripe = (int)((va >> 6) & StripeMask);
            lock (_locks[stripe])
            {
                return _versions[stripe];
            }
        }

        public void InvalidateStripe(ulong va)
        {
            int stripe = (int)((va >> 6) & StripeMask);
            lock (_locks[stripe])
            {
                _versions[stripe]++;
            }
        }

        public void BumpVersionLocked(int stripe)
        {
            _versions[stripe]++;
        }

        public ulong GetVersionLocked(int stripe) => _versions[stripe];
    }

    internal sealed class InterpreterDiskCacheLoadState : IDiskCacheLoadState
    {
        public event Action<LoadState, int, int> StateChanged;

        public void Cancel()
        {
        }

        public void Dispose()
        {
            StateChanged = null;
        }
    }

    /// <summary>
    /// Per-process CPU context for <see cref="InterpreterEngine"/>.
    /// Maintains a bounded, data-only decoded basic-block cache with range invalidation
    /// so repeated guest loops run quickly without allocating any executable pages.
    /// </summary>
    public sealed class InterpreterCpuContext : ICpuContext
    {
        /// <summary>
        /// Upper bound on cached decoded basic blocks per process (~6-8 MB heap data)
        /// to stay friendly with iOS Jetsam limits.
        /// </summary>
        public const int MaxCachedBlocks = 16_384;

        private readonly ITickSource _tickSource;
        private readonly IMemoryManager _memory;
        private readonly bool _for64Bit;
        private readonly ExclusiveMonitor _exclusiveMonitor = new();
        // Four immutable entries per set. Readers do not acquire a lock, and
        // a full set replaces one entry instead of flushing the entire cache.
        private const int Ways = 4;
        private const int SetCount = MaxCachedBlocks / Ways;
        private readonly DecodedBlock[] _blocks = new DecodedBlock[MaxCachedBlocks];
        private readonly byte[] _victims = new byte[SetCount];
        private readonly object _cacheLock = new();
        private int _cachedCount;
        private long _cacheInvalidations;
        private bool _disposed;

        internal IMemoryManager Memory => _memory;
        internal int CachedBlockCount => Volatile.Read(ref _cachedCount);
        internal long CacheInvalidationCount => Volatile.Read(ref _cacheInvalidations);

        public InterpreterCpuContext(ITickSource tickSource, IMemoryManager memory, bool for64Bit)
        {
            _tickSource = tickSource;
            _memory = memory;
            _for64Bit = for64Bit;

            _memory.UnmapEvent += UnmapHandler;
        }

        private void UnmapHandler(ulong address, ulong size)
        {
            InvalidateCacheRegion(address, size);
        }

        /// <inheritdoc/>
        public IExecutionContext CreateExecutionContext(ExceptionCallbacks exceptionCallbacks)
        {
            return new InterpreterExecutionContext(_tickSource, exceptionCallbacks, _exclusiveMonitor);
        }

        /// <inheritdoc/>
        public void Execute(IExecutionContext context, ulong address)
        {
            var interpContext = (InterpreterExecutionContext)context;
            interpContext.ResetForRun(address);

            if (!_for64Bit || interpContext.IsAarch32)
            {
                // AArch32 guest binaries are outside the A64 interpreter scope.
                interpContext.OnUndefined(address, 0);
                return;
            }

            A64Executor.RunLoop(this, interpContext);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static int FirstSlot(ulong address)
        {
            // Mix higher bits so page-aligned functions need not share one set.
            ulong word = address >> 2;
            return (int)((word ^ (word >> 12) ^ (word >> 24)) & (SetCount - 1)) * Ways;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        internal DecodedBlock GetOrDecodeBlock(ulong address)
        {
            int first = FirstSlot(address);
            for (int i = first; i < first + Ways; i++)
            {
                DecodedBlock block = Volatile.Read(ref _blocks[i]);
                if (block != null && block.StartAddress == address)
                {
                    return block;
                }
            }

            return DecodeAndPublish(address, first);
        }

        private DecodedBlock DecodeAndPublish(ulong address, int first)
        {
            while (true)
            {
                // Never read guest memory under the cache lock. An unmap or
                // IC IVAU between fetch and publish requires a fresh decode.
                long version = Volatile.Read(ref _cacheInvalidations);
                DecodedBlock decoded = A64Decoder.DecodeBlock(_memory, address);
                lock (_cacheLock)
                {
                    if (_disposed)
                    {
                        throw new ObjectDisposedException(nameof(InterpreterCpuContext));
                    }

                    if (version != _cacheInvalidations)
                    {
                        continue;
                    }

                    int slot = -1;
                    for (int i = first; i < first + Ways; i++)
                    {
                        DecodedBlock other = _blocks[i];
                        if (other != null && other.StartAddress == address)
                        {
                            return other;
                        }
                        if (other == null && slot == -1)
                        {
                            slot = i;
                        }
                    }

                    if (slot < 0)
                    {
                        int set = first / Ways;
                        slot = first + _victims[set];
                        _victims[set] = (byte)((_victims[set] + 1) % Ways);
                    }
                    else
                    {
                        _cachedCount++;
                    }

                    Volatile.Write(ref _blocks[slot], decoded);
                    return decoded;
                }
            }
        }

        /// <inheritdoc/>
        public void InvalidateCacheRegion(ulong address, ulong size)
        {
            if (size == 0)
            {
                return;
            }

            lock (_cacheLock)
            {
                Interlocked.Increment(ref _cacheInvalidations);
                if (_cachedCount == 0)
                {
                    return;
                }

                // A short write can only touch blocks starting within one
                // maximum block length before it. Include unaligned ranges.
                if (size <= 1024)
                {
                    const ulong maxLength = A64Decoder.MaxBlockInstructions * 4;
                    ulong start = unchecked(address - (maxLength - 1));
                    ulong words = ((start & 3) + maxLength - 1 + size + 3) / 4;
                    for (ulong i = 0; i < words; i++)
                    {
                        int first = FirstSlot(unchecked(start + i * 4));
                        InvalidateSlots(first, first + Ways, address, size);
                    }
                }
                else
                {
                    InvalidateSlots(0, MaxCachedBlocks, address, size);
                }
            }
        }

        private void InvalidateSlots(int first, int end, ulong address, ulong size)
        {
            for (int i = first; i < end; i++)
            {
                DecodedBlock block = _blocks[i];
                // Unsigned distance tests work even if either interval wraps.
                if (block != null &&
                    (unchecked(block.StartAddress - address) < size ||
                     unchecked(address - block.StartAddress) < unchecked(block.EndAddress - block.StartAddress)))
                {
                    Volatile.Write(ref _blocks[i], null);
                    _cachedCount--;
                }
            }
        }

        /// <inheritdoc/>
        public IDiskCacheLoadState LoadDiskCache(string titleIdText, string displayVersion, bool enabled)
        {
            return new InterpreterDiskCacheLoadState();
        }

        /// <inheritdoc/>
        public void PrepareCodeRange(ulong address, ulong size)
        {
            // Decoded blocks are constructed lazily as pure data on first execution.
        }

        public void Dispose()
        {
            lock (_cacheLock)
            {
                if (_disposed)
                {
                    return;
                }

                _disposed = true;
                Array.Clear(_blocks);
                _cachedCount = 0;
            }

            _memory.UnmapEvent -= UnmapHandler;
        }
    }
}
