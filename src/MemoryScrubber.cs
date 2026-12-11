using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace USBGuard
{
    public static class MemoryScrubber
    {
        public const int DryRunDiagnosticBufferBytes = 4 * 1024 * 1024; // 4 MB
        public const int DefaultChunkSizeBytes = 32 * 1024 * 1024;      // 32 MB
        public const int HardTimeBudgetMs = 800;

        private const int WriteStripeBytes = 1 * 1024 * 1024;           // 1 MB
        private const int MinChunkBytes = 4 * 1024 * 1024;              // 4 MB
        private const ulong MinPhysicalHeadroomBytes = 512UL * 1024UL * 1024UL; // 512 MB
        private const ulong MinVirtualHeadroomBytes = 256UL * 1024UL * 1024UL;  // 256 MB
        private const ulong MaxScrubCap64BitBytes = 1024UL * 1024UL * 1024UL;   // 1 GB
        private const ulong MaxScrubCap32BitBytes = 256UL * 1024UL * 1024UL;    // 256 MB

        private const uint MEM_COMMIT = 0x1000;
        private const uint MEM_RESERVE = 0x2000;
        private const uint MEM_RELEASE = 0x8000;
        private const uint PAGE_READWRITE = 0x04;

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr VirtualAlloc(
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint flAllocationType,
            uint flProtect);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool VirtualFree(
            IntPtr lpAddress,
            UIntPtr dwSize,
            uint dwFreeType);

        /// <summary>
        /// Computes a conservative byte budget for user-mode free-RAM scrubbing that leaves
        /// at least max(512 MB, 25% of total physical RAM) untouched so Windows does not
        /// page active processes to pagefile.sys.
        /// </summary>
        public static ulong ComputeSafeScrubBudgetBytes(
            ulong totalPhys,
            ulong availPhys,
            ulong availPageFile,
            ulong availVirtual,
            bool is64Bit)
        {
            if (totalPhys == 0)
            {
                return 0;
            }

            ulong quarterPhys = totalPhys / 4UL;
            ulong headroom = quarterPhys > MinPhysicalHeadroomBytes
                ? quarterPhys
                : MinPhysicalHeadroomBytes;

            if (availPhys <= headroom || availPageFile <= headroom || availVirtual <= MinVirtualHeadroomBytes)
            {
                return 0;
            }

            ulong fromPhys = availPhys - headroom;
            ulong fromPage = availPageFile - headroom;
            ulong fromVirtual = availVirtual - MinVirtualHeadroomBytes;

            ulong budget = fromPhys < fromPage ? fromPhys : fromPage;
            if (fromVirtual < budget)
            {
                budget = fromVirtual;
            }

            ulong maxCap = is64Bit ? MaxScrubCap64BitBytes : MaxScrubCap32BitBytes;
            if (budget > maxCap)
            {
                budget = maxCap;
            }

            // Round down to 4 KB page boundary.
            return budget & ~4095UL;
        }

        /// <summary>
        /// Performs a best-effort, bounded user-mode free-RAM scrub.
        /// When dryRun is true, allocates and scrubs only a safe 4 MB diagnostic buffer
        /// so the scrub pipeline can be verified without stalling the machine.
        /// When dryRun is false, scrubs distinct free physical pages up to the safe
        /// headroom-bounded cap within a strict 800ms time budget, then releases all chunks.
        /// </summary>
        public static bool ScrubFreeRam(bool dryRun, out long bytesScrubbed)
        {
            bytesScrubbed = 0;

            if (dryRun)
            {
                return RunDryRunDiagnosticScrub(out bytesScrubbed);
            }

            return RunBoundedFreeRamScrub(out bytesScrubbed);
        }

        private static bool RunDryRunDiagnosticScrub(out long bytesScrubbed)
        {
            bytesScrubbed = 0;
            IntPtr buffer = IntPtr.Zero;
            byte[] patternStripe = null;
            byte[] zeroStripe = null;

            try
            {
                buffer = VirtualAlloc(
                    IntPtr.Zero,
                    new UIntPtr((uint)DryRunDiagnosticBufferBytes),
                    MEM_COMMIT | MEM_RESERVE,
                    PAGE_READWRITE);

                if (buffer == IntPtr.Zero)
                {
                    return false;
                }

                patternStripe = CreatePatternStripe(WriteStripeBytes, 0xA5);
                zeroStripe = new byte[WriteStripeBytes];

                long scrubbed = ScrubAllocatedRegion(
                    buffer,
                    DryRunDiagnosticBufferBytes,
                    patternStripe,
                    zeroStripe,
                    null,
                    0);

                bytesScrubbed = scrubbed;
                return scrubbed == DryRunDiagnosticBufferBytes;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (buffer != IntPtr.Zero)
                {
                    try
                    {
                        VirtualFree(buffer, UIntPtr.Zero, MEM_RELEASE);
                    }
                    catch
                    {
                    }
                }

                if (patternStripe != null)
                {
                    Array.Clear(patternStripe, 0, patternStripe.Length);
                }
            }
        }

        private static bool RunBoundedFreeRamScrub(out long bytesScrubbed)
        {
            bytesScrubbed = 0;
            Stopwatch sw = Stopwatch.StartNew();

            MEMORYSTATUSEX initialStatus;
            if (!TryQueryMemoryStatus(out initialStatus))
            {
                return false;
            }

            bool is64Bit = IntPtr.Size >= 8;
            ulong totalBudget = ComputeSafeScrubBudgetBytes(
                initialStatus.ullTotalPhys,
                initialStatus.ullAvailPhys,
                initialStatus.ullAvailPageFile,
                initialStatus.ullAvailVirtual,
                is64Bit);

            if (totalBudget < (ulong)MinChunkBytes)
            {
                return true;
            }

            List<IntPtr> allocatedChunks = new List<IntPtr>();
            byte[] patternStripe = null;
            byte[] zeroStripe = null;

            try
            {
                patternStripe = CreatePatternStripe(WriteStripeBytes, 0xA5);
                zeroStripe = new byte[WriteStripeBytes];

                while ((ulong)bytesScrubbed < totalBudget && sw.ElapsedMilliseconds < HardTimeBudgetMs)
                {
                    MEMORYSTATUSEX currentStatus;
                    if (!TryQueryMemoryStatus(out currentStatus))
                    {
                        break;
                    }

                    ulong currentSafeRemaining = ComputeSafeScrubBudgetBytes(
                        currentStatus.ullTotalPhys,
                        currentStatus.ullAvailPhys,
                        currentStatus.ullAvailPageFile,
                        currentStatus.ullAvailVirtual,
                        is64Bit);

                    if (currentSafeRemaining < (ulong)MinChunkBytes)
                    {
                        break;
                    }

                    ulong remainingBudget = totalBudget - (ulong)bytesScrubbed;
                    ulong desired = (ulong)DefaultChunkSizeBytes;
                    if (remainingBudget < desired)
                    {
                        desired = remainingBudget;
                    }
                    if (currentSafeRemaining < desired)
                    {
                        desired = currentSafeRemaining;
                    }

                    // Align down to 4 KB page boundary.
                    desired = desired & ~4095UL;
                    if (desired < 4096UL)
                    {
                        break;
                    }

                    int chunkBytes = (int)desired;
                    IntPtr chunk = VirtualAlloc(
                        IntPtr.Zero,
                        new UIntPtr((uint)chunkBytes),
                        MEM_COMMIT | MEM_RESERVE,
                        PAGE_READWRITE);

                    if (chunk == IntPtr.Zero)
                    {
                        break;
                    }

                    // Hold chunks until finally so each VirtualAlloc claims distinct free physical pages.
                    allocatedChunks.Add(chunk);

                    long scrubbedInChunk = ScrubAllocatedRegion(
                        chunk,
                        chunkBytes,
                        patternStripe,
                        zeroStripe,
                        sw,
                        HardTimeBudgetMs);

                    bytesScrubbed += scrubbedInChunk;

                    if (scrubbedInChunk < chunkBytes)
                    {
                        break;
                    }
                }

                return true;
            }
            catch
            {
                return bytesScrubbed > 0;
            }
            finally
            {
                for (int i = 0; i < allocatedChunks.Count; i++)
                {
                    IntPtr ptr = allocatedChunks[i];
                    if (ptr != IntPtr.Zero)
                    {
                        try
                        {
                            VirtualFree(ptr, UIntPtr.Zero, MEM_RELEASE);
                        }
                        catch
                        {
                        }
                    }
                }

                if (patternStripe != null)
                {
                    Array.Clear(patternStripe, 0, patternStripe.Length);
                }
            }
        }

        private static long ScrubAllocatedRegion(
            IntPtr baseAddress,
            int regionBytes,
            byte[] patternStripe,
            byte[] zeroStripe,
            Stopwatch timer,
            int timeBudgetMs)
        {
            int offset = 0;
            int stripeSize = patternStripe.Length;

            while (offset < regionBytes)
            {
                if (timer != null && timer.ElapsedMilliseconds >= timeBudgetMs)
                {
                    break;
                }

                int remaining = regionBytes - offset;
                int copyLen = remaining < stripeSize ? remaining : stripeSize;
                IntPtr dest = IntPtr.Add(baseAddress, offset);

                // Write non-zero pattern then zero per stripe so DRAM lines are dirtied and left zeroed.
                Marshal.Copy(patternStripe, 0, dest, copyLen);
                Thread.MemoryBarrier();
                Marshal.Copy(zeroStripe, 0, dest, copyLen);
                Thread.MemoryBarrier();

                offset += copyLen;
            }

            return offset;
        }

        private static byte[] CreatePatternStripe(int size, byte pattern)
        {
            byte[] buffer = new byte[size];
            for (int i = 0; i < buffer.Length; i++)
            {
                buffer[i] = pattern;
            }
            return buffer;
        }

        private static bool TryQueryMemoryStatus(out MEMORYSTATUSEX status)
        {
            status = new MEMORYSTATUSEX();
            status.dwLength = (uint)Marshal.SizeOf(typeof(MEMORYSTATUSEX));
            try
            {
                return GlobalMemoryStatusEx(ref status);
            }
            catch
            {
                return false;
            }
        }
    }
}
