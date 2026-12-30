using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using read_memory_64_bit;

namespace AlternateUiHost;

/*
Finds the address of the UI root in a game client, once per client process.

The address stays valid for as long as the client runs, and finding it means scanning the client's
memory. So it is kept in memory for this host and on disk for the next one: restarting the host, or
starting a second one on another port, does not search again.

Processes are identified by id AND start time, because Windows reuses process ids.
*/
public sealed class UIRootAddressSearch
{
    readonly record struct ProcessKey(int ProcessId, long StartTimeTicks);

    static readonly ConcurrentDictionary<ProcessKey, UIRootAddressSearch> searches = new();

    static readonly TimeSpan retryDuration = TimeSpan.FromMinutes(2);

    static readonly TimeSpan pauseBetweenRetries = TimeSpan.FromSeconds(10);

    readonly ProcessKey key;

    volatile bool requested;

    public System.Diagnostics.Stopwatch Elapsed { get; } = System.Diagnostics.Stopwatch.StartNew();

    volatile Outcome outcome;

    //  Null while the search is running.
    public Outcome CompletedOutcome => outcome;

    public sealed record Outcome(ulong? Address);

    UIRootAddressSearch(ProcessKey key)
    {
        this.key = key;
    }

    /*
    The search for this process, started if there is none. Null when there is no such process.

    A search that found nothing is reported once and then forgotten, so that asking again searches
    again. It used to be remembered until the host restarted.
    */
    public static UIRootAddressSearch ForProcess(int processId)
    {
        if (KeyFromProcessId(processId) is not { } key)
            return null;

        var search = GetOrStart(key);

        search.requested = true;

        if (search.CompletedOutcome is { Address: null })
            searches.TryRemove(new KeyValuePair<ProcessKey, UIRootAddressSearch>(key, search));

        return search;
    }

    /*
    Get the search going before anyone asks. Only for a client whose window title names a character:
    before that the client is still loading, and what it shows then is not what we are after.
    */
    public static void StartAhead(int processId, string mainWindowTitle)
    {
        if (!TitleNamesCharacter(mainWindowTitle))
            return;

        if (KeyFromProcessId(processId) is { } key)
            GetOrStart(key);
    }

    static bool TitleNamesCharacter(string mainWindowTitle) =>
        mainWindowTitle?.StartsWith("EVE - ", StringComparison.Ordinal) ?? false;

    static UIRootAddressSearch GetOrStart(ProcessKey key)
    {
        var fresh = new UIRootAddressSearch(key);

        var search = searches.GetOrAdd(key, fresh);

        if (ReferenceEquals(search, fresh))
            Task.Run(search.Run);

        return search;
    }

    void Run()
    {
        ulong? address = null;

        try
        {
            address = Find();
        }
        catch (Exception e)
        {
            //  An exception must still complete the search, or the page would wait forever.
            Console.WriteLine("Search for the UI root in process " + key.ProcessId + " failed: " + e);
        }

        Console.WriteLine(
            "Search for the UI root in process " + key.ProcessId + " took " +
            Elapsed.ElapsedMilliseconds + " ms: " + (address?.ToString() ?? "nothing found"));

        outcome = new Outcome(address);

        if (address is null && !requested)
            searches.TryRemove(new KeyValuePair<ProcessKey, UIRootAddressSearch>(key, this));
    }

    ulong? Find()
    {
        if (SavedAddresses.Load(key) is { } saved && IsUIRootWithContent(saved))
            return saved;

        var address =
            LargestTree(EveOnline64.EnumeratePossibleAddressesForUIRootObjectsFromProcessId(key.ProcessId));

        //  A client that is still starting has no UI root yet. Give it time, using the cheap scan only.
        while (address is null && requested && Elapsed.Elapsed < retryDuration &&
            KeyFromProcessId(key.ProcessId) == key)
        {
            System.Threading.Thread.Sleep(pauseBetweenRetries);

            address = LargestTree(UIRootSearch.EnumerateCandidatesInLikelyRegions(key.ProcessId));
        }

        if (address is { } found && ProcessShowsCharacter())
            SavedAddresses.Save(key, found);

        return address;
    }

    ulong? LargestTree(IEnumerable<ulong> candidates)
    {
        using var memoryReader = new MemoryReaderFromLiveProcess(key.ProcessId);

        return
            candidates
            .Select(candidate => EveOnline64.ReadUITreeFromAddress(candidate, memoryReader, 99))
            .Where(uiTree => uiTree is not null)
            .OrderByDescending(uiTree => uiTree.EnumerateSelfAndDescendants().Count())
            .FirstOrDefault()
            ?.pythonObjectAddress;
    }

    bool IsUIRootWithContent(ulong address)
    {
        using var memoryReader = new MemoryReaderFromLiveProcess(key.ProcessId);

        return
            EveOnline64.ReadUITreeFromAddress(address, memoryReader, 1) is { } node &&
            node.pythonObjectTypeName is "UIRoot" &&
            node.children?.Any() is true;
    }

    bool ProcessShowsCharacter()
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(key.ProcessId);

            return TitleNamesCharacter(process.MainWindowTitle);
        }
        catch (Exception e) when (e is ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    static ProcessKey? KeyFromProcessId(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);

            return new ProcessKey(processId, process.StartTime.ToUniversalTime().Ticks);
        }
        catch (Exception e) when (
            e is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    /*
    One line per client process: process id, start time, address. Losing this file only costs a
    search, so a failure to read or write it is reported and otherwise ignored.
    */
    static class SavedAddresses
    {
        static readonly object fileLock = new();

        static readonly string filePath =
            Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Sanderling",
                "ui-root-addresses.txt");

        public static ulong? Load(ProcessKey key)
        {
            lock (fileLock)
            {
                return ReadAll().TryGetValue(key, out var address) ? address : null;
            }
        }

        public static void Save(ProcessKey key, ulong address)
        {
            lock (fileLock)
            {
                var entries = ReadAll();

                entries[key] = address;

                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(filePath));

                    //  Dropping the clients that are gone keeps the file from growing.
                    File.WriteAllLines(
                        filePath,
                        entries
                        .Where(entry => KeyFromProcessId(entry.Key.ProcessId) == entry.Key)
                        .Select(entry => $"{entry.Key.ProcessId} {entry.Key.StartTimeTicks} {entry.Value}"));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    Console.WriteLine("Failed to save the UI root address: " + e.Message);
                }
            }
        }

        static Dictionary<ProcessKey, ulong> ReadAll()
        {
            var entries = new Dictionary<ProcessKey, ulong>();

            try
            {
                if (!File.Exists(filePath))
                    return entries;

                foreach (var line in File.ReadAllLines(filePath))
                {
                    var parts = line.Split(' ');

                    if (parts.Length is 3 &&
                        int.TryParse(parts[0], out var processId) &&
                        long.TryParse(parts[1], out var startTimeTicks) &&
                        ulong.TryParse(parts[2], out var address))
                    {
                        entries[new ProcessKey(processId, startTimeTicks)] = address;
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                Console.WriteLine("Failed to read the saved UI root addresses: " + e.Message);
            }

            return entries;
        }
    }
}
