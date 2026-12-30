using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;

namespace read_memory_64_bit;

/*
 * Finds UIRoot objects in a live client without reading all of its memory.
 *
 * `EveOnline64.EnumeratePossibleAddressesForUIRootObjects` reads every committed region three
 * times. Measured 2026-12-29 (client 24.02, 8 GB laptop), that is 4 GB per pass and about 50 s in
 * total, and more than half of it buys nothing: 956 MB are write-combined graphics memory, which
 * the CPU reads back at under 100 MB/s and which cannot hold a python object.
 *
 * What makes the narrower scan sound:
 *
 *  - The metatype `type` is a static object of the python DLL, so it lies in a writable section of
 *    a loaded image. That is some 50 MB, instead of a whole pass.
 *  - The UIRoot class and its instances are heap objects, so they lie in private, writable,
 *    normally cached memory.
 * */
static public class UIRootSearch
{
    public record struct MemoryRegion(
        ulong baseAddress,
        ulong length,
        WinApi.MemoryInformationType type,
        WinApi.MemoryInformationProtection protection);

    //  Below the large object heap threshold, so scanning gigabytes does not pile up garbage there.
    const int ChunkSize = 0x10000;

    //  ob_refcnt, ob_type, ob_size, tp_name: what has to be in the chunk to judge a candidate.
    const int HeaderSize = 4 * sizeof(ulong);

    static public IImmutableList<ulong> EnumerateCandidatesInLikelyRegions(int processId)
    {
        using var memoryReader = new MemoryReaderFromLiveProcess(processId);

        return EnumerateCandidatesInLikelyRegions(ReadCommittedRegions(processId), memoryReader);
    }

    static public IImmutableList<ulong> EnumerateCandidatesInLikelyRegions(
        IReadOnlyList<MemoryRegion> regions,
        IMemoryReader memoryReader)
    {
        var metatypes = new HashSet<ulong>();

        foreach (var region in regions.Where(CanHoldStaticObjects))
        {
            ScanRegion(
                region,
                memoryReader,
                (address, ob_type, tp_name) =>
                {
                    if (ob_type == address && IsNullTerminatedAscii(tp_name, "type", memoryReader))
                        metatypes.Add(address);
                });
        }

        if (metatypes.Count is 0)
            return [];

        var heapRegions = regions.Where(CanHoldHeapObjects).ToImmutableArray();

        var rootTypes = new HashSet<ulong>();
        var instances = new HashSet<ulong>();

        var regionsToRepeat = 0;

        /*
         * One pass looks for the class and, from the moment it is known, for the instances too.
         * Only the regions up to the place where the last class turned up need a second look.
         * */
        for (var regionIndex = 0; regionIndex < heapRegions.Length; ++regionIndex)
        {
            ScanRegion(
                heapRegions[regionIndex],
                memoryReader,
                (address, ob_type, tp_name) =>
                {
                    if (rootTypes.Contains(ob_type))
                        instances.Add(address);

                    if (metatypes.Contains(ob_type) &&
                        IsNullTerminatedAscii(tp_name, "UIRoot", memoryReader) &&
                        rootTypes.Add(address))
                    {
                        regionsToRepeat = regionIndex + 1;
                    }
                });
        }

        for (var regionIndex = 0; regionIndex < regionsToRepeat; ++regionIndex)
        {
            ScanRegion(
                heapRegions[regionIndex],
                memoryReader,
                (address, ob_type, _) =>
                {
                    if (rootTypes.Contains(ob_type))
                        instances.Add(address);
                });
        }

        return [.. instances.Order()];
    }

    static bool CanHoldStaticObjects(MemoryRegion region) =>
        region.type is WinApi.MemoryInformationType.MEM_IMAGE && IsReadableAndWritable(region.protection);

    static bool CanHoldHeapObjects(MemoryRegion region) =>
        region.type is WinApi.MemoryInformationType.MEM_PRIVATE && IsReadableAndWritable(region.protection);

    static bool IsReadableAndWritable(WinApi.MemoryInformationProtection protection)
    {
        const WinApi.MemoryInformationProtection writable =
            WinApi.MemoryInformationProtection.PAGE_READWRITE |
            WinApi.MemoryInformationProtection.PAGE_WRITECOPY |
            WinApi.MemoryInformationProtection.PAGE_EXECUTE_READWRITE |
            WinApi.MemoryInformationProtection.PAGE_EXECUTE_WRITECOPY;

        const WinApi.MemoryInformationProtection excluded =
            WinApi.MemoryInformationProtection.PAGE_GUARD |
            WinApi.MemoryInformationProtection.PAGE_NOCACHE |
            WinApi.MemoryInformationProtection.PAGE_WRITECOMBINE;

        return (protection & writable) != 0 && (protection & excluded) == 0;
    }

    static void ScanRegion(
        MemoryRegion region,
        IMemoryReader memoryReader,
        Action<ulong, ulong, ulong> inspect)
    {
        //  Consecutive chunks overlap by one header, so none is missed for straddling two reads.
        for (ulong offset = 0; offset + HeaderSize <= region.length; offset += ChunkSize - HeaderSize)
        {
            var length = (int)Math.Min(ChunkSize, region.length - offset);

            if (memoryReader.ReadBytes(region.baseAddress + offset, length) is not { } chunk)
                continue;

            var words = MemoryMarshal.Cast<byte, ulong>(chunk.Span);

            for (var index = 0; index + 3 < words.Length; ++index)
            {
                var ob_type = words[index + 1];

                //  Rejects most words without the cost of a delegate call.
                if (ob_type < 0x10000 || (ob_type & 7) != 0 || 0x7fff_ffff_ffff < ob_type)
                    continue;

                inspect(region.baseAddress + offset + (ulong)index * sizeof(ulong), ob_type, words[index + 3]);
            }
        }
    }

    static bool IsNullTerminatedAscii(ulong address, string expected, IMemoryReader memoryReader)
    {
        if (memoryReader.ReadBytes(address, expected.Length + 1) is not { } bytes ||
            bytes.Length != expected.Length + 1)
        {
            return false;
        }

        for (var i = 0; i < expected.Length; ++i)
        {
            if (bytes.Span[i] != expected[i])
                return false;
        }

        return bytes.Span[expected.Length] is 0;
    }

    static IReadOnlyList<MemoryRegion> ReadCommittedRegions(int processId)
    {
        var regions = new List<MemoryRegion>();

        var processHandle =
            WinApi.OpenProcess(
                (int)WinApi.ProcessAccessFlags.QueryInformation,
                false,
                dwProcessId: processId);

        if (processHandle == IntPtr.Zero)
            return regions;

        try
        {
            ulong address = 0;

            var infoSize = (uint)Marshal.SizeOf<WinApi.MEMORY_BASIC_INFORMATION64>();

            while (WinApi.VirtualQueryEx(processHandle, (IntPtr)(long)address, out var info, infoSize) != 0)
            {
                if (info.State is (int)WinApi.MemoryInformationState.MEM_COMMIT)
                {
                    regions.Add(
                        new MemoryRegion(
                            info.BaseAddress,
                            info.RegionSize,
                            (WinApi.MemoryInformationType)info.Type,
                            (WinApi.MemoryInformationProtection)info.Protect));
                }

                var next = info.BaseAddress + info.RegionSize;

                if (next <= address)
                    break;

                address = next;
            }
        }
        finally
        {
            WinApi.CloseHandle(processHandle);
        }

        return regions;
    }
}
