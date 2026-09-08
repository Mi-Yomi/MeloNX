using Ryujinx.Common;
using Ryujinx.Memory;
using System;
using System.Collections.Generic;
using System.Diagnostics;

namespace Ryujinx.Cpu
{
    class PrivateMemoryAllocator : PrivateMemoryAllocatorImpl<PrivateMemoryAllocator.Block>
    {
        public const ulong InvalidOffset = ulong.MaxValue;

        private readonly Func<MemoryBlock, ulong, ulong, bool> _markReusableCallback;
        private readonly Func<MemoryBlock, ulong, ulong, bool> _reuseCallback;

        public class Block : IComparable<Block>
        {
            public MemoryBlock Memory { get; private set; }
            public ulong Size { get; }

            private readonly struct Range : IComparable<Range>
            {
                public ulong Offset { get; }
                public ulong Size { get; }

                public Range(ulong offset, ulong size)
                {
                    Offset = offset;
                    Size = size;
                }

                public int CompareTo(Range other)
                {
                    return Offset.CompareTo(other.Offset);
                }
            }

            private readonly List<Range> _freeRanges;
            private readonly List<Range> _reusableRanges;
            private ulong _allocatedEnd;

            public Block(MemoryBlock memory, ulong size)
            {
                Memory = memory;
                Size = size;
                _freeRanges =
                [
                    new(0, size)
                ];
                _reusableRanges = [];
            }

            public ulong Allocate(ulong size, ulong alignment)
            {
                return Allocate(size, alignment, out _);
            }

            public ulong Allocate(ulong size, ulong alignment, out ulong reusedSize)
            {
                reusedSize = 0;

                for (int i = 0; i < _freeRanges.Count; i++)
                {
                    Range range = _freeRanges[i];

                    ulong alignedOffset = BitUtils.AlignUp(range.Offset, alignment);
                    ulong sizeDelta = alignedOffset - range.Offset;
                    ulong usableSize = range.Size - sizeDelta;

                    if (sizeDelta < range.Size && usableSize >= size)
                    {
                        _freeRanges.RemoveAt(i);

                        if (sizeDelta != 0)
                        {
                            InsertFreeRange(range.Offset, sizeDelta);
                        }

                        ulong endOffset = range.Offset + range.Size;
                        ulong remainingSize = endOffset - (alignedOffset + size);
                        if (remainingSize != 0)
                        {
                            InsertFreeRange(endOffset - remainingSize, remainingSize);
                        }

                        // Only the prefix below the previous high-water mark can contain old data.
                        // Keep the mark on free so a later, larger allocation clears its reused prefix.
                        reusedSize = alignedOffset < _allocatedEnd ? Math.Min(size, _allocatedEnd - alignedOffset) : 0;
                        _allocatedEnd = Math.Max(_allocatedEnd, alignedOffset + size);

                        return alignedOffset;
                    }
                }

                return InvalidOffset;
            }

            public void Free(ulong offset, ulong size)
            {
                InsertFreeRangeComingled(offset, size);
            }

            public void MarkReusable(ulong offset, ulong size)
            {
                ulong endOffset = offset + size;
                int index = 0;

                while (index < _reusableRanges.Count && _reusableRanges[index].Offset + _reusableRanges[index].Size < offset)
                {
                    index++;
                }

                while (index < _reusableRanges.Count && _reusableRanges[index].Offset <= endOffset)
                {
                    Range existing = _reusableRanges[index];
                    offset = Math.Min(offset, existing.Offset);
                    endOffset = Math.Max(endOffset, existing.Offset + existing.Size);
                    _reusableRanges.RemoveAt(index);
                }

                _reusableRanges.Insert(index, new Range(offset, endOffset - offset));
            }

            public bool TryReuse(
                ulong offset,
                ulong size,
                Func<MemoryBlock, ulong, ulong, bool> reuseCallback)
            {
                if (_reusableRanges.Count == 0)
                {
                    return true;
                }

                ulong endOffset = offset + size;
                List<Range> overlaps = [];

                for (int index = 0; index < _reusableRanges.Count; index++)
                {
                    Range reusable = _reusableRanges[index];
                    ulong reusableEnd = reusable.Offset + reusable.Size;

                    if (reusableEnd <= offset)
                    {
                        continue;
                    }

                    if (reusable.Offset >= endOffset)
                    {
                        break;
                    }

                    ulong overlapStart = Math.Max(offset, reusable.Offset);
                    ulong overlapEnd = Math.Min(endOffset, reusableEnd);
                    overlaps.Add(new Range(overlapStart, overlapEnd - overlapStart));
                }

                foreach (Range overlap in overlaps)
                {
                    if (!reuseCallback(Memory, overlap.Offset, overlap.Size))
                    {
                        return false;
                    }

                    // A later range can fail after Darwin has already accepted this one.
                    // Retire each successful interval immediately so a retry never sends
                    // MADV_FREE_REUSE for pages whose ownership was already reclaimed.
                    RemoveReusableRange(overlap.Offset, overlap.Size);
                }

                return true;
            }

            private void RemoveReusableRange(ulong offset, ulong size)
            {
                ulong endOffset = offset + size;

                for (int index = _reusableRanges.Count - 1; index >= 0; index--)
                {
                    Range reusable = _reusableRanges[index];
                    ulong reusableEnd = reusable.Offset + reusable.Size;

                    if (reusableEnd <= offset || reusable.Offset >= endOffset)
                    {
                        continue;
                    }

                    _reusableRanges.RemoveAt(index);

                    if (reusableEnd > endOffset)
                    {
                        _reusableRanges.Insert(index, new Range(endOffset, reusableEnd - endOffset));
                    }

                    if (reusable.Offset < offset)
                    {
                        _reusableRanges.Insert(index, new Range(reusable.Offset, offset - reusable.Offset));
                    }
                }
            }

            private void InsertFreeRange(ulong offset, ulong size)
            {
                Range range = new(offset, size);
                int index = _freeRanges.BinarySearch(range);
                if (index < 0)
                {
                    index = ~index;
                }

                _freeRanges.Insert(index, range);
            }

            private void InsertFreeRangeComingled(ulong offset, ulong size)
            {
                ulong endOffset = offset + size;
                Range range = new(offset, size);
                int index = _freeRanges.BinarySearch(range);
                if (index < 0)
                {
                    index = ~index;
                }

                if (index < _freeRanges.Count && _freeRanges[index].Offset == endOffset)
                {
                    endOffset = _freeRanges[index].Offset + _freeRanges[index].Size;
                    _freeRanges.RemoveAt(index);
                }

                if (index > 0 && _freeRanges[index - 1].Offset + _freeRanges[index - 1].Size == offset)
                {
                    offset = _freeRanges[index - 1].Offset;
                    _freeRanges.RemoveAt(--index);
                }

                range = new Range(offset, endOffset - offset);

                _freeRanges.Insert(index, range);
            }

            public bool IsTotallyFree()
            {
                if (_freeRanges.Count == 1 && _freeRanges[0].Size == Size)
                {
                    Debug.Assert(_freeRanges[0].Offset == 0);
                    return true;
                }

                return false;
            }

            public int CompareTo(Block other)
            {
                return Size.CompareTo(other.Size);
            }

            public virtual void Destroy()
            {
                Memory.Dispose();
            }
        }

        public PrivateMemoryAllocator(
            ulong blockAlignment,
            MemoryAllocationFlags allocationFlags,
            Func<MemoryBlock, ulong, ulong, bool> markReusableCallback = null,
            Func<MemoryBlock, ulong, ulong, bool> reuseCallback = null) : base(blockAlignment, allocationFlags)
        {
            _markReusableCallback = markReusableCallback ??
                (static (memory, offset, size) => memory.TryMarkReusable(offset, size));
            _reuseCallback = reuseCallback ??
                (static (memory, offset, size) => memory.TryReuse(offset, size));
        }

        public PrivateMemoryAllocation Allocate(ulong size, ulong alignment, bool zeroFill = false)
        {
            Allocation allocation = Allocate(size, alignment, CreateBlock);

            // MADV_FREE_REUSABLE changes Darwin's ownership accounting. Reclaim ownership
            // before zeroing the range or exposing it through a new guest mapping.
            if (allocation.ReusedSize != 0)
            {
                if (!allocation.Block.TryReuse(allocation.Offset, allocation.ReusedSize, _reuseCallback))
                {
                    throw new InvalidOperationException("Failed to reclaim ownership of reusable private memory.");
                }
            }

            // The never-allocated tail remains OS-zero and can stay physically uncommitted.
            // Clear only the prefix that may contain an earlier guest allocation.
            if (zeroFill && allocation.ReusedSize != 0)
            {
                allocation.Block.Memory.Fill(allocation.Offset, allocation.ReusedSize, 0);
            }

            return new PrivateMemoryAllocation(this, allocation.Block, allocation.Offset, allocation.Size);
        }

        private Block CreateBlock(MemoryBlock memory, ulong size)
        {
            return new Block(memory, size);
        }

        protected override void OnFree(Block block, ulong offset, ulong size, bool isTotallyFree)
        {
            if (!isTotallyFree)
            {
                if (_markReusableCallback(block.Memory, offset, size))
                {
                    block.MarkReusable(offset, size);
                }
            }
        }
    }

    class PrivateMemoryAllocatorImpl<T> : IDisposable where T : PrivateMemoryAllocator.Block
    {
        private const ulong InvalidOffset = ulong.MaxValue;

        public readonly struct Allocation
        {
            public T Block { get; }
            public ulong Offset { get; }
            public ulong Size { get; }
            public ulong ReusedSize { get; }

            public Allocation(T block, ulong offset, ulong size, ulong reusedSize)
            {
                Block = block;
                Offset = offset;
                Size = size;
                ReusedSize = reusedSize;
            }
        }

        private readonly List<T> _blocks;

        private readonly ulong _blockAlignment;
        private readonly MemoryAllocationFlags _allocationFlags;

        public PrivateMemoryAllocatorImpl(ulong blockAlignment, MemoryAllocationFlags allocationFlags)
        {
            _blocks = [];
            _blockAlignment = blockAlignment;
            _allocationFlags = allocationFlags;
        }

        protected Allocation Allocate(ulong size, ulong alignment, Func<MemoryBlock, ulong, T> createBlock)
        {
            // Ensure we have a sane alignment value.
            if ((ulong)(int)alignment != alignment || (int)alignment <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(alignment), $"Invalid alignment 0x{alignment:X}.");
            }

            for (int i = 0; i < _blocks.Count; i++)
            {
                T block = _blocks[i];

                if (block.Size >= size)
                {
                    ulong offset = block.Allocate(size, alignment, out ulong reusedSize);
                    if (offset != InvalidOffset)
                    {
                        return new Allocation(block, offset, size, reusedSize);
                    }
                }
            }

            ulong blockAlignedSize = BitUtils.AlignUp(size, _blockAlignment);

            MemoryBlock memory = new(blockAlignedSize, _allocationFlags);
            T newBlock = createBlock(memory, blockAlignedSize);

            InsertBlock(newBlock);

            ulong newBlockOffset = newBlock.Allocate(size, alignment, out ulong newBlockReusedSize);
            Debug.Assert(newBlockOffset != InvalidOffset);

            return new Allocation(newBlock, newBlockOffset, size, newBlockReusedSize);
        }

        public void Free(T block, ulong offset, ulong size)
        {
            block.Free(offset, size);

            bool isTotallyFree = block.IsTotallyFree();

            OnFree(block, offset, size, isTotallyFree);

            if (isTotallyFree)
            {
                for (int i = 0; i < _blocks.Count; i++)
                {
                    if (_blocks[i] == block)
                    {
                        _blocks.RemoveAt(i);
                        break;
                    }
                }

                block.Destroy();
            }
        }

        protected virtual void OnFree(T block, ulong offset, ulong size, bool isTotallyFree)
        {
        }

        private void InsertBlock(T block)
        {
            int index = _blocks.BinarySearch(block);
            if (index < 0)
            {
                index = ~index;
            }

            _blocks.Insert(index, block);
        }

        public void Dispose()
        {
            for (int i = 0; i < _blocks.Count; i++)
            {
                _blocks[i].Destroy();
            }

            _blocks.Clear();
        }
    }
}
