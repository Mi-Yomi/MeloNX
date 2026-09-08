using NUnit.Framework;
using Ryujinx.Cpu;
using Ryujinx.Memory;
using System;
using System.Collections.Generic;

namespace Ryujinx.Tests.Cpu
{
    class PrivateMemoryAllocatorTests
    {
        private const ulong PageSize = 0x4000;

        [Test]
        public void FreshTailDoesNotRequireClearing()
        {
            PrivateMemoryAllocator.Block block = new(null, 8 * PageSize);

            Assert.AreEqual(0UL, block.Allocate(PageSize, PageSize, out ulong firstReusedSize));
            Assert.AreEqual(0UL, firstReusedSize);
            Assert.AreEqual(PageSize, block.Allocate(2 * PageSize, PageSize, out ulong tailReusedSize));
            Assert.AreEqual(0UL, tailReusedSize,
                "An untouched tail in an existing OS allocation must not require eager zeroing.");
        }

        [Test]
        public void FreedRangeRequiresClearingWhenReused()
        {
            PrivateMemoryAllocator.Block block = new(null, 8 * PageSize);
            block.Allocate(PageSize, PageSize);
            ulong releasedOffset = block.Allocate(2 * PageSize, PageSize);
            block.Free(releasedOffset, 2 * PageSize);

            Assert.AreEqual(releasedOffset, block.Allocate(PageSize, PageSize, out ulong reusedSize));
            Assert.AreEqual(PageSize, reusedSize,
                "Freeing a range must retain its initialization history.");
        }

        [Test]
        public void AllocationSpanningReusedPrefixAndFreshTailClearsOnlyPrefix()
        {
            PrivateMemoryAllocator.Block block = new(null, 8 * PageSize);
            block.Allocate(PageSize, PageSize);
            ulong releasedOffset = block.Allocate(2 * PageSize, PageSize);
            block.Free(releasedOffset, 2 * PageSize);

            Assert.AreEqual(releasedOffset, block.Allocate(4 * PageSize, PageSize, out ulong reusedSize));
            Assert.AreEqual(2 * PageSize, reusedSize,
                "Coalescing a freed range with fresh tail space must preserve the old prefix length.");

            block.Free(releasedOffset, 4 * PageSize);
            block.Allocate(4 * PageSize, PageSize, out ulong secondReusedSize);
            Assert.AreEqual(4 * PageSize, secondReusedSize,
                "The formerly fresh suffix is part of the used region after allocation.");
        }

        [Test]
        public void FailedAllocationDoesNotAdvanceInitializationHistory()
        {
            PrivateMemoryAllocator.Block block = new(null, 4 * PageSize);
            block.Allocate(PageSize, PageSize);

            Assert.AreEqual(PrivateMemoryAllocator.InvalidOffset,
                block.Allocate(4 * PageSize, PageSize, out ulong failedReusedSize));
            Assert.AreEqual(0UL, failedReusedSize);
            Assert.AreEqual(PageSize, block.Allocate(3 * PageSize, PageSize, out ulong reusedSize));
            Assert.AreEqual(0UL, reusedSize);
        }

        [Test]
        public void AlignmentUsesTheActualAllocationOffset()
        {
            PrivateMemoryAllocator.Block block = new(null, 8 * PageSize);
            block.Allocate(PageSize, PageSize);

            Assert.AreEqual(4 * PageSize, block.Allocate(PageSize, 4 * PageSize, out ulong freshReusedSize));
            Assert.AreEqual(0UL, freshReusedSize);

            block.Free(4 * PageSize, PageSize);
            Assert.AreEqual(4 * PageSize, block.Allocate(2 * PageSize, 4 * PageSize, out ulong reusedSize));
            Assert.AreEqual(PageSize, reusedSize);
        }

        [Test]
        public void PartialBlockFreeRequestsReusableMarkButWholeBlockFreeDoesNot()
        {
            List<(MemoryBlock Memory, ulong Offset, ulong Size)> markRequests = [];

            using PrivateMemoryAllocator allocator = new(
                8 * PageSize,
                MemoryAllocationFlags.Mirrorable,
                (memory, offset, size) =>
                {
                    markRequests.Add((memory, offset, size));
                    return true;
                });

            PrivateMemoryAllocation first = allocator.Allocate(PageSize, PageSize);
            PrivateMemoryAllocation second = allocator.Allocate(PageSize, PageSize);

            MemoryBlock block = first.Memory;

            first.Dispose();

            Assert.That(markRequests, Has.Count.EqualTo(1));
            Assert.Multiple(() =>
            {
                Assert.That(markRequests[0].Memory, Is.SameAs(block));
                Assert.That(markRequests[0].Offset, Is.EqualTo(0UL));
                Assert.That(markRequests[0].Size, Is.EqualTo(PageSize));
            });

            second.Dispose();

            Assert.That(markRequests, Has.Count.EqualTo(1),
                "Destroying a wholly free backing block should replace a redundant reusable mark request.");
        }

        [Test]
        public void ReusedRangeReclaimsDarwinOwnershipBeforeItIsReturned()
        {
            List<string> lifecycle = [];

            using PrivateMemoryAllocator allocator = new(
                8 * PageSize,
                MemoryAllocationFlags.Mirrorable,
                (memory, offset, size) =>
                {
                    lifecycle.Add($"mark:{offset:X}:{size:X}");
                    return true;
                },
                (memory, offset, size) =>
                {
                    lifecycle.Add($"reuse:{offset:X}:{size:X}");
                    return true;
                });

            PrivateMemoryAllocation first = allocator.Allocate(PageSize, PageSize);
            PrivateMemoryAllocation neighbour = allocator.Allocate(PageSize, PageSize);

            first.Dispose();
            PrivateMemoryAllocation replacement = allocator.Allocate(PageSize, PageSize, zeroFill: true);

            Assert.That(lifecycle, Is.EqualTo(new[]
            {
                $"mark:0:{PageSize:X}",
                $"reuse:0:{PageSize:X}",
            }));

            replacement.Dispose();
            neighbour.Dispose();
        }

        [Test]
        public void FreshTailDoesNotRequestDarwinReuse()
        {
            int reuseRequests = 0;

            using PrivateMemoryAllocator allocator = new(
                8 * PageSize,
                MemoryAllocationFlags.Mirrorable,
                (memory, offset, size) => true,
                (memory, offset, size) =>
                {
                    reuseRequests++;
                    return true;
                });

            PrivateMemoryAllocation first = allocator.Allocate(PageSize, PageSize);
            PrivateMemoryAllocation fresh = allocator.Allocate(PageSize, PageSize);

            Assert.That(reuseRequests, Is.Zero);

            first.Dispose();
            fresh.Dispose();
        }

        [Test]
        public void FailedReusableMarkDoesNotRequireReuse()
        {
            int reuseRequests = 0;

            using PrivateMemoryAllocator allocator = new(
                8 * PageSize,
                MemoryAllocationFlags.Mirrorable,
                (memory, offset, size) => false,
                (memory, offset, size) =>
                {
                    reuseRequests++;
                    return true;
                });

            PrivateMemoryAllocation first = allocator.Allocate(PageSize, PageSize);
            PrivateMemoryAllocation neighbour = allocator.Allocate(PageSize, PageSize);
            first.Dispose();

            PrivateMemoryAllocation replacement = allocator.Allocate(PageSize, PageSize, zeroFill: true);

            Assert.That(reuseRequests, Is.Zero);

            replacement.Dispose();
            neighbour.Dispose();
        }

        [Test]
        public void FailedReuseDoesNotExposeReusableMemory()
        {
            using PrivateMemoryAllocator allocator = new(
                8 * PageSize,
                MemoryAllocationFlags.Mirrorable,
                (memory, offset, size) => true,
                (memory, offset, size) => false);

            PrivateMemoryAllocation first = allocator.Allocate(PageSize, PageSize);
            PrivateMemoryAllocation neighbour = allocator.Allocate(PageSize, PageSize);
            first.Dispose();

            Assert.Throws<InvalidOperationException>(() => allocator.Allocate(PageSize, PageSize, zeroFill: true));

            neighbour.Dispose();
        }

        [Test]
        public void ReusableRangeTrackingPreservesUnclaimedSides()
        {
            PrivateMemoryAllocator.Block block = new(null, 4 * PageSize);
            List<(ulong Offset, ulong Size)> reuseRequests = [];

            block.MarkReusable(0, 3 * PageSize);

            Assert.That(block.TryReuse(
                PageSize,
                PageSize,
                (memory, offset, size) =>
                {
                    reuseRequests.Add((offset, size));
                    return true;
                }), Is.True);

            Assert.That(block.TryReuse(
                0,
                3 * PageSize,
                (memory, offset, size) =>
                {
                    reuseRequests.Add((offset, size));
                    return true;
                }), Is.True);

            Assert.That(reuseRequests, Is.EqualTo(new[]
            {
                (PageSize, PageSize),
                (0UL, PageSize),
                (2 * PageSize, PageSize),
            }));
        }

        [Test]
        public void PartialReuseFailureRetiresOnlyAcceptedIntervals()
        {
            PrivateMemoryAllocator.Block block = new(null, 4 * PageSize);
            List<(ulong Offset, ulong Size)> reuseRequests = [];
            int attempts = 0;

            block.MarkReusable(0, PageSize);
            block.MarkReusable(2 * PageSize, PageSize);

            Assert.That(block.TryReuse(
                0,
                3 * PageSize,
                (memory, offset, size) =>
                {
                    reuseRequests.Add((offset, size));
                    return ++attempts != 2;
                }), Is.False);

            Assert.That(block.TryReuse(
                0,
                3 * PageSize,
                (memory, offset, size) =>
                {
                    reuseRequests.Add((offset, size));
                    return true;
                }), Is.True);

            Assert.That(reuseRequests, Is.EqualTo(new[]
            {
                (0UL, PageSize),
                (2 * PageSize, PageSize),
                (2 * PageSize, PageSize),
            }));
        }
    }
}
