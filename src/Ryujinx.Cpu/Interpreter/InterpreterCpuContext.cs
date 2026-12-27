using ARMeilleure.Memory;
using System;
using System.Collections.Concurrent;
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
        private readonly ConcurrentDictionary<ulong, DecodedBlock> _blockCache = new();
        private long _cacheInvalidations;
        private bool _disposed;

        internal IMemoryManager Memory => _memory;
        internal int CachedBlockCount => _blockCache.Count;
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

        internal DecodedBlock GetOrDecodeBlock(ulong address)
        {
            if (_blockCache.TryGetValue(address, out DecodedBlock cached))
            {
                return cached;
            }

            DecodedBlock block = A64Decoder.DecodeBlock(_memory, address);

            if (_blockCache.Count >= MaxCachedBlocks)
            {
                // Bounded eviction for iOS Jetsam headroom: flush data cache and continue cleanly.
                _blockCache.Clear();
                Interlocked.Increment(ref _cacheInvalidations);
            }

            _blockCache[address] = block;
            return block;
        }

        /// <inheritdoc/>
        public void InvalidateCacheRegion(ulong address, ulong size)
        {
            if (_blockCache.IsEmpty)
            {
                return;
            }

            ulong end = unchecked(address + size);
            bool wraps = end < address;

            foreach (var kvp in _blockCache)
            {
                DecodedBlock block = kvp.Value;
                bool overlaps = wraps
                    ? (block.EndAddress > address || block.StartAddress < end)
                    : (block.StartAddress < end && block.EndAddress > address);

                if (overlaps)
                {
                    _blockCache.TryRemove(kvp.Key, out _);
                }
            }

            Interlocked.Increment(ref _cacheInvalidations);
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
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _memory.UnmapEvent -= UnmapHandler;
            _blockCache.Clear();
        }
    }
}
