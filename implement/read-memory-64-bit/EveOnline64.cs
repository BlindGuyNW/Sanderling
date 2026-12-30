using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using System.Runtime.InteropServices;

namespace read_memory_64_bit;


public class EveOnline64
{
    /*
     * Tries the regions that can hold the objects first and falls back to scanning everything, so a
     * client that allocates differently than we expect costs time rather than a missing UI root.
     * */
    static public IImmutableList<ulong> EnumeratePossibleAddressesForUIRootObjectsFromProcessId(int processId)
    {
        var fromLikelyRegions = UIRootSearch.EnumerateCandidatesInLikelyRegions(processId);

        if (0 < fromLikelyRegions.Count)
            return fromLikelyRegions;

        return EnumeratePossibleAddressesForUIRootObjectsInAllRegionsFromProcessId(processId);
    }

    static public IImmutableList<ulong> EnumeratePossibleAddressesForUIRootObjectsInAllRegionsFromProcessId(int processId)
    {
        using var memoryReader = new MemoryReaderFromLiveProcess(processId);

        var (committedMemoryRegions, _) = ReadCommittedMemoryRegionsWithoutContentFromProcessId(processId);

        return EnumeratePossibleAddressesForUIRootObjects(committedMemoryRegions, memoryReader);
    }

    static public (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsWithContentFromProcessId(int processId)
    {
        var genericResult = ReadCommittedMemoryRegionsFromProcessId(processId, readContent: true);

        return genericResult;
    }

    static public (IImmutableList<(ulong baseAddress, ulong length)> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsWithoutContentFromProcessId(int processId)
    {
        var genericResult = ReadCommittedMemoryRegionsFromProcessId(processId, readContent: false);

        var memoryRegions =
            genericResult.memoryRegions
            .Select(memoryRegion => (baseAddress: memoryRegion.baseAddress, length: memoryRegion.length))
            .ToImmutableList();

        return (memoryRegions, genericResult.logEntries);
    }

    static public (IImmutableList<SampleMemoryRegion> memoryRegions, IImmutableList<string> logEntries)
        ReadCommittedMemoryRegionsFromProcessId(
        int processId,
        bool readContent)
    {
        var logEntries = new List<string>();

        void logLine(string lineText)
        {
            logEntries.Add(lineText);
            //  Console.WriteLine(lineText);
        }

        logLine("Reading from process " + processId + ".");

        var processHandle =
            WinApi.OpenProcess(
                (int)(WinApi.ProcessAccessFlags.QueryInformation | WinApi.ProcessAccessFlags.VirtualMemoryRead),
                false,
                dwProcessId: processId);

        long address = 0;

        var committedRegions = new List<SampleMemoryRegion>();

        do
        {
            int result =
                WinApi.VirtualQueryEx(
                    processHandle,
                    lpAddress: (IntPtr)address,
                    out WinApi.MEMORY_BASIC_INFORMATION64 m,
                    (uint)Marshal.SizeOf<WinApi.MEMORY_BASIC_INFORMATION64>());

            var regionProtection = (WinApi.MemoryInformationProtection)m.Protect;

            logLine(
                $"{m.BaseAddress}-" +
                $"{(uint)m.BaseAddress + (uint)m.RegionSize - 1} : {m.RegionSize}" +
                $" bytes result={result}, state={(WinApi.MemoryInformationState)m.State}" +
                $", type={(WinApi.MemoryInformationType)m.Type}, protection={regionProtection}");

            if (address == (long)m.BaseAddress + (long)m.RegionSize)
                break;

            address = (long)m.BaseAddress + (long)m.RegionSize;

            if (m.State != (int)WinApi.MemoryInformationState.MEM_COMMIT)
                continue;

            var protectionFlagsToSkip =
                WinApi.MemoryInformationProtection.PAGE_GUARD |
                WinApi.MemoryInformationProtection.PAGE_NOACCESS;

            var matchingFlagsToSkip = protectionFlagsToSkip & regionProtection;

            if (matchingFlagsToSkip != 0)
            {
                logLine($"Skipping region beginning at {m.BaseAddress:X} as it has flags {matchingFlagsToSkip}.");
                continue;
            }

            var regionBaseAddress = m.BaseAddress;

            byte[] regionContent = null;

            if (readContent)
            {
                UIntPtr bytesRead = UIntPtr.Zero;
                var regionContentBuffer = new byte[(long)m.RegionSize];

                WinApi.ReadProcessMemory(
                    processHandle,
                    regionBaseAddress,
                    regionContentBuffer,
                    (UIntPtr)regionContentBuffer.LongLength,
                    ref bytesRead);

                if (bytesRead.ToUInt64() != (ulong)regionContentBuffer.LongLength)
                {
                    throw new Exception(
                        $"Failed to ReadProcessMemory at 0x{regionBaseAddress:X}: Only read " + bytesRead + " bytes.");
                }

                regionContent = regionContentBuffer;
            }

            committedRegions.Add(
                new SampleMemoryRegion(
                    baseAddress: regionBaseAddress,
                    length: m.RegionSize,
                    content: regionContent));

        }
        while (true);

        logLine(
            $"Found {committedRegions.Count} committed regions with a total size of " +
            $"{committedRegions.Select(region => (long)region.length).Sum()}.");

        return (committedRegions.ToImmutableList(), logEntries.ToImmutableList());
    }

    static public IImmutableList<ulong> EnumeratePossibleAddressesForUIRootObjects(
        IEnumerable<(ulong baseAddress, ulong length)> memoryRegions,
        IMemoryReader memoryReader)
    {
        var memoryRegionsOrderedByAddress =
            memoryRegions
            .OrderBy(memoryRegion => memoryRegion.baseAddress)
            .ToImmutableArray();

        string ReadNullTerminatedAsciiStringFromAddressUpTo255(ulong address)
        {
            var asMemory = memoryReader.ReadBytes(address, 0x100);

            if (asMemory is null)
                return null;

            var asSpan = asMemory.Value.Span;

            var length = 0;

            for (var i = 0; i < asSpan.Length; ++i)
            {
                length = i;

                if (asSpan[i] == 0)
                    break;
            }

            return System.Text.Encoding.ASCII.GetString(asSpan[..length]);
        }

        ReadOnlyMemory<ulong>? ReadMemoryRegionContentAsULongArray((ulong baseAddress, ulong length) memoryRegion)
        {
            var lengthAsInt = (int)memoryRegion.length;

            if (lengthAsInt < 0)
                return null;

            if (int.MaxValue < memoryRegion.length)
            {
                /*
                 * TODO: Check if Windows API could possibly report such large memory regions.
                 * If that is the case, implement reading in chunks.
                 * */
                return null;
            }

            var asByteArray =
                memoryReader.ReadBytes(memoryRegion.baseAddress, lengthAsInt);

            if (asByteArray is null)
                return null;

            return TransformMemoryContent.AsULongMemory(asByteArray.Value);
        }

        IEnumerable<ulong> EnumerateCandidatesForPythonTypeObjectType()
        {
            IEnumerable<ulong> EnumerateCandidatesForPythonTypeObjectTypeInMemoryRegion((ulong baseAddress, ulong length) memoryRegion)
            {
                var memoryRegionContentAsULongArray =
                    ReadMemoryRegionContentAsULongArray(memoryRegion);

                if (memoryRegionContentAsULongArray is null)
                    yield break;

                for (var candidateAddressIndex = 0; candidateAddressIndex < memoryRegionContentAsULongArray.Value.Length - 4; ++candidateAddressIndex)
                {
                    var candidateAddressInProcess = memoryRegion.baseAddress + (ulong)candidateAddressIndex * 8;

                    var candidate_ob_type = memoryRegionContentAsULongArray.Value.Span[candidateAddressIndex + 1];

                    if (candidate_ob_type != candidateAddressInProcess)
                        continue;

                    var candidate_tp_name =
                        ReadNullTerminatedAsciiStringFromAddressUpTo255(
                            memoryRegionContentAsULongArray.Value.Span[candidateAddressIndex + 3]);

                    if (candidate_tp_name is not "type")
                        continue;

                    yield return candidateAddressInProcess;
                }
            }

            return
                memoryRegionsOrderedByAddress
                .AsParallel()
                .WithDegreeOfParallelism(2)
                .SelectMany(EnumerateCandidatesForPythonTypeObjectTypeInMemoryRegion)
                .ToImmutableArray();
        }

        IEnumerable<(ulong address, string tp_name)> EnumerateCandidatesForPythonTypeObjects(
            IImmutableList<ulong> typeObjectCandidatesAddresses)
        {
            if (typeObjectCandidatesAddresses.Count < 1)
                yield break;

            var typeAddressMin = typeObjectCandidatesAddresses.Min();
            var typeAddressMax = typeObjectCandidatesAddresses.Max();

            foreach (var memoryRegion in memoryRegionsOrderedByAddress)
            {
                var memoryRegionContentAsULongArray = ReadMemoryRegionContentAsULongArray(memoryRegion);

                if (memoryRegionContentAsULongArray is null)
                    continue;

                for (var candidateAddressIndex = 0; candidateAddressIndex < memoryRegionContentAsULongArray.Value.Length - 4; ++candidateAddressIndex)
                {
                    var candidateAddressInProcess = memoryRegion.baseAddress + (ulong)candidateAddressIndex * 8;

                    var candidate_ob_type = memoryRegionContentAsULongArray.Value.Span[candidateAddressIndex + 1];

                    {
                        //  This check is redundant with the following one. It just implements a specialization to optimize runtime expenses.
                        if (candidate_ob_type < typeAddressMin || typeAddressMax < candidate_ob_type)
                            continue;
                    }

                    if (!typeObjectCandidatesAddresses.Contains(candidate_ob_type))
                        continue;

                    var candidate_tp_name =
                        ReadNullTerminatedAsciiStringFromAddressUpTo255(
                            memoryRegionContentAsULongArray.Value.Span[candidateAddressIndex + 3]);

                    if (candidate_tp_name is null)
                        continue;

                    yield return (candidateAddressInProcess, candidate_tp_name);
                }
            }
        }

        IEnumerable<ulong> EnumerateCandidatesForInstancesOfPythonType(
            IImmutableList<ulong> typeObjectCandidatesAddresses)
        {
            if (typeObjectCandidatesAddresses.Count < 1)
                yield break;

            var typeAddressMin = typeObjectCandidatesAddresses.Min();
            var typeAddressMax = typeObjectCandidatesAddresses.Max();

            foreach (var memoryRegion in memoryRegionsOrderedByAddress)
            {
                var memoryRegionContentAsULongArray = ReadMemoryRegionContentAsULongArray(memoryRegion);

                if (memoryRegionContentAsULongArray is null)
                    continue;

                for (var candidateAddressIndex = 0; candidateAddressIndex < memoryRegionContentAsULongArray.Value.Length - 4; ++candidateAddressIndex)
                {
                    var candidateAddressInProcess = memoryRegion.baseAddress + (ulong)candidateAddressIndex * 8;

                    var candidate_ob_type = memoryRegionContentAsULongArray.Value.Span[candidateAddressIndex + 1];

                    {
                        //  This check is redundant with the following one. It just implements a specialization to reduce processing time.
                        if (candidate_ob_type < typeAddressMin || typeAddressMax < candidate_ob_type)
                            continue;
                    }

                    if (!typeObjectCandidatesAddresses.Contains(candidate_ob_type))
                        continue;

                    yield return candidateAddressInProcess;
                }
            }
        }

        var uiRootTypeObjectCandidatesAddresses =
            EnumerateCandidatesForPythonTypeObjects(EnumerateCandidatesForPythonTypeObjectType().ToImmutableList())
            .Where(typeObject => typeObject.tp_name == "UIRoot")
            .Select(typeObject => typeObject.address)
            .ToImmutableList();

        return
            EnumerateCandidatesForInstancesOfPythonType(uiRootTypeObjectCandidatesAddresses)
            .ToImmutableList();
    }

    struct PyDictEntry
    {
        public ulong hash;

        public ulong key;

        public ulong value;
    }

    static readonly IImmutableSet<string> DictEntriesOfInterestKeys =
        ImmutableHashSet.Create(
            "_top",
            "_left",
            "_width",
            "_height",
            "_displayX",
            "_displayY",
            "_displayHeight",
            "_displayWidth",
            "_name",
            "_text",
            "_setText",
            "children",
            "texturePath",
            "_bgTexturePath",
            "_hint",
            "_display",

            //  HPGauges
            "lastShield",
            "lastArmor",
            "lastStructure",

            //  Found in "ShipHudSpriteGauge"
            "_lastValue",

            //  Found in "ModuleButton"
            "ramp_active",

            //  Found in the Transforms contained in "ShipModuleButtonRamps"
            "_rotation",

            //  Found under OverviewEntry in Sprite named "iconSprite"
            "_color",

            //  Found in "SE_TextlineCore"
            "_sr",

            //  Found in "_sr" Bunch
            "htmlstr",

            /*
             * 2026-07-27 The attributes of one `<a>` in a rich-text browser widget, on the
             * `Link` nodes named "textlink" that the client puts under the widget's `links`
             * container. Nothing else on those nodes says which link they are: they carry no
             * text, and an empty "_hint".
             *
             * Needed because the nodes do not correspond one-to-one with the anchors in
             * "htmlstr", so pairing them by order sends a click to the wrong target. A link
             * whose text wraps is one node per drawn line -- the agent conversation's station
             * link is two, at the same "href" -- and a link wrapping an image is no node at all.
             * The "href" is what identifies the anchor.
             * */
            "attrs",

            /*
             * 2026-07-27 Found in the "attrs" Bunch above: the anchor's own text, and what it
             * points at. "linkText" is the only place the link's words survive -- the node holds
             * no "_setText" and an empty "_hint" -- and "url" is what tells two nodes of one
             * wrapped link apart from two different links.
             * */
            "linkText",
            "url",

            /*
             * 2026-07-26 The text of the multi-line text widgets -- "EditPlainText" and the
             * "SE_EditTextlineCore" lines under it, which carry an item description, a note, a
             * mail body. None of those nodes carries "_setText" or "_text": the client hands the
             * text to the renderer and the widget keeps no copy, so the reading had the geometry
             * of every line (an item description came through as five nodes named "entry_0" to
             * "entry_4", correct heights and widths, no characters) and none of the text.
             *
             * "_sr.paragraphs" is a list of "Tr2GlyphString", one per logical paragraph, and each
             * one does carry the text -- see `ReadingFromPythonType_Tr2GlyphString`. Paragraphs
             * rather than the per-line "_sr.node.glyphString" on purpose: the line objects hold
             * the text already broken at the wrap points the client happened to draw, which reads
             * aloud as sentences chopped mid-clause.
             * */
            "paragraphs",

            /*
             * 2026-07-26 What separates an editable text area from a read-only one. Both are
             * "EditPlainText", so the paragraphs above cannot tell them apart, and the alternate
             * UI read the corporation application's "Application Text" box -- a free text area
             * the player has to fill in -- as prose, exactly as it reads an item description.
             * "readonly" is the client's own flag for that difference.
             *
             * It does NOT on its own mark a text area, and reading it that way was a bug caught
             * just before it shipped: the client puts the flag on its one-line fields too, all
             * of them False -- "searchEdit", "QuickFilterEdit", the tax-rate fields. Six nodes
             * in a whole reading carry it, and only one of the six was the text area. What picks
             * that one out is the flag together with "paragraphs" below; see `isEditableTextArea`
             * in ParseUserInterface.elm.
             *
             * The field's current content is "paragraphs" above, not the "currChars" the widget
             * also carries: typing "test probe" into the live application box left "currChars"
             * empty and put the text in "paragraphs". "currChars" belongs to "Scroll", which
             * "EditPlainText" derives from, and buffers type-ahead search in a scrolling list.
             * */
            "readonly",

            // 2023-01-03 Sample with PhotonUI: process-sample-ebdfff96e7.zip
            "_texturePath",
            "_opacity",
            "_bgColor",
            "isExpanded",

            /*
             * 2026-07-25 Whether a control is greyed out. The client draws this state, but until
             * these keys were copied the reading showed only the drawing -- a dimmed icon or a
             * desaturated frame -- which no colour test separates reliably from the several other
             * reasons the client draws something faintly. Four keys because four widget families
             * each name it their own way, all four seen on the "Imicus (Frigate): Information"
             * window: "enabled" on MenuButtonIcon (the window's Previous/Next), "isDisabled" on
             * SkillPanelToggleButtonLarge (the mastery level tabs), "_enabled" on Checkbox, and
             * "_interaction_state" on the newer Button family, which carries neither of the first
             * two -- ApplySkillPointsButton, BuyAndTrainButton, CreateSkillPlanButton.
             * */
            "enabled",
            "isDisabled",
            "_enabled",
            "_interaction_state",

            /*
             * 2026-07-25 Which of a set of controls is the current one, and whether a checkbox is
             * ticked. Same story as the keys above: the client states it, and without these the
             * only evidence is a SelectionIndicatorLine's colour alpha, which by its own admission
             * cannot tell tabs apart because a tab strip draws its one line beside the tabs rather
             * than inside the selected one.
             *
             * "_selected" on the Tab, InventoryTab and SideNavigationEntry families, and on
             * ColumnHeader, where it marks the sorted column. "isSelected" on
             * SkillPanelToggleButtonLarge and the ButtonIcon family. "_checked" on Checkbox.
             *
             * "isActive" and "_pressed" are deliberately absent: the first reads True on nearly
             * every live widget and means alive rather than current, and the second is a transient
             * mouse state. Both were measured and rejected rather than not looked at.
             * */
            "_selected",
            "isSelected",
            "_checked",

            /*
             * 2026-07-26 The same question for the rows of a util menu -- the menu a panel's small
             * menu button opens into "l_utilmenu". Those rows are not Checkboxes: the market
             * filter menu's "Automatically refresh market data" is a "UtilMenuCheckBox", of the
             * client's own "UtilMenuEntryBase" family, and it carries neither "_checked" nor a
             * "self_ok" sprite. It states its state in "isChecked" and nowhere else, so without
             * this key the row read as a plain button and the page could not say whether the
             * setting was on. Measured on the market window's filter menu.
             * */
            "isChecked",

            /*
             * 2026-07-25 Which way a sorted column is sorted, on ColumnHeader: 1 ascending, -1
             * descending. Measured rather than assumed, by clicking the station hangar list's Name
             * header and re-reading: "_direction" went 1 -> -1 on that header alone while the six
             * others stayed at 1, and the rows flipped from A-Z to Z-A (with the active ship pinned
             * at the top in both). The uniform 1 on unsorted columns is a default and means
             * nothing; only the header whose "_selected" is true is sorted at all.
             * */
            "_direction",

            /*
             * 2026-07-27 Whether the client hit-tests a node at all. Carbon's three values,
             * as measured across a whole reading: 0 takes no mouse input and neither does
             * anything under it, 1 takes it, 2 passes it to the children (every plain
             * container reads 2).
             *
             * This is the only evidence for a control the client has taken off screen without
             * taking out of the tree. The AIR career program stacks its three rings -- careers,
             * activities, goals -- at the same 800x800 rect and shows one, and the two it hides
             * keep `_opacity` 1 and a full display region, so every visibility test we had said
             * they were on screen. The alternate UI offered all of them, and a click on one of
             * the hidden ones landed on whichever visible node shared its coordinates: clicking
             * the "Market" activity selected "Complete Entrepreneur Mission 4" instead, which
             * reads as a control that does nothing. Reported 2026-07-27; the nine hidden
             * `ActivityNode`s read `_pickState` 0 and the ten shown `GoalNode`s read 1.
             *
             * It does not replace the `enabled` / `isDisabled` / `_enabled` /
             * `_interaction_state` keys above. A control the client greys out is also 0 -- the
             * eight `ResizeHandle`s of a maximized window carry `_enabled` False and 0 together
             * -- so 0 alone cannot tell "greyed out, still on screen, say so" from "not on
             * screen at all". Those keys answer the first, this one the second; see
             * `isSilentlyInert` in Frontend/View/GenericWindow.elm.
             * */
            "_pickState");

    struct LocalMemoryReadingTools
    {
        public IMemoryReader memoryReader;

        public Func<ulong, IImmutableDictionary<string, ulong>> getDictionaryEntriesWithStringKeys;

        public Func<ulong, string> GetPythonTypeNameFromPythonObjectAddress;

        public Func<ulong, object> GetDictEntryValueRepresentation;
    }

    static readonly IImmutableDictionary<string, Func<ulong, LocalMemoryReadingTools, object>> specializedReadingFromPythonType =
        ImmutableDictionary<string, Func<ulong, LocalMemoryReadingTools, object>>.Empty
        .Add("str", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_str))
        .Add("unicode", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_unicode))
        .Add("int", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_int))
        .Add("bool", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_bool))
        .Add("float", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_float))
        .Add("PyColor", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_PyColor))
        .Add("Bunch", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_Bunch))
        /*
         * 2024-05-26 observed dict entry with key "_setText" pointing to a python object of type "Link".
         * The client used that instance of "Link" to display "Current Solar System" label in the location info panel.
         * */
        .Add("Link", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_Link))
        /*
         * 2026-07-25 observed dict entry with key "_interaction_state" pointing to a python object
         * of type "set". The newer Button family keeps the state it draws a control in there --
         * ApplySkillPointsButton, BuyAndTrainButton, CreateSkillPlanButton, UndockButton -- and
         * carries no "enabled" or "isDisabled" of its own, so without this the reading could not
         * tell a live button of that family from a greyed one. "frozenset" shares the layout and
         * appears on the same controls' underlays.
         * */
        .Add("set", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_set))
        .Add("frozenset", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_set))
        .Add("InteractionState", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_InteractionState))
        .Add("list", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_list))
        /*
         * 2026-07-26 The renderer's laid-out text. Despite the Trinity name it is an ordinary
         * python object with an instance dict, and its "text" entry is the source string the
         * client drew -- which is the only copy of a description, note or mail body that survives
         * anywhere the reading can reach.
         * */
        .Add("Tr2GlyphString", new Func<ulong, LocalMemoryReadingTools, object>(ReadingFromPythonType_Tr2GlyphString));

    /*
     * Where instances of this object's type keep their __dict__, read from the type rather than
     * assumed. The readers above that hardcode 0x10 happen to be right for the widget classes they
     * were written for; "Tr2GlyphString" keeps its dict elsewhere, so this asks the type.
     * PyTypeObject.tp_dictoffset, 64-bit CPython 2.7:
     * https://github.com/python/cpython/blob/2.7/Include/object.h
     * */
    static ulong? GetInstanceDictionaryAddress(ulong objectAddress, IMemoryReader memoryReader)
    {
        const int tp_dictoffset_offset = 0x120;

        var objectMemory = memoryReader.ReadBytes(objectAddress, 0x10);

        if (objectMemory?.Length is not 0x10)
            return null;

        var typeObjectAddress = BitConverter.ToUInt64(objectMemory.Value.Span[0x08..]);

        var typeObjectMemory = memoryReader.ReadBytes(typeObjectAddress + tp_dictoffset_offset, 8);

        if (typeObjectMemory?.Length is not 8)
            return null;

        var dictOffset = BitConverter.ToUInt64(typeObjectMemory.Value.Span);

        if (dictOffset is 0 || 0x1000 < dictOffset)
            return null;

        var dictionaryReferenceMemory = memoryReader.ReadBytes(objectAddress + dictOffset, 8);

        if (dictionaryReferenceMemory?.Length is not 8)
            return null;

        var dictionaryAddress = BitConverter.ToUInt64(dictionaryReferenceMemory.Value.Span);

        if (dictionaryAddress is 0)
            return null;

        return dictionaryAddress;
    }

    static object ReadingFromPythonType_Tr2GlyphString(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        /*
         * The consumer discards exactly this sentence (`textOfFailedReading` in
         * ParseUserInterface.elm) rather than showing the player text the client never displayed,
         * so the failure paths here answer in it instead of inventing their own wording.
         * */
        const string textOfFailedReading = "Failed to read string bytes.";

        if (GetInstanceDictionaryAddress(address, memoryReadingTools.memoryReader) is not { } dictionaryAddress)
            return textOfFailedReading;

        var dictionaryEntries = memoryReadingTools.getDictionaryEntriesWithStringKeys(dictionaryAddress);

        if (dictionaryEntries is null)
            return textOfFailedReading;

        if (!dictionaryEntries.TryGetValue("text", out var textAddress))
            return textOfFailedReading;

        return memoryReadingTools.GetDictEntryValueRepresentation(textAddress);
    }

    /*
     * 2026-07-26 Added so that "_sr.paragraphs" -- a list of "Tr2GlyphString" -- can be followed.
     * Elements go back through `GetDictEntryValueRepresentation`, so a list of strings reads as
     * strings and anything without a reader of its own keeps the generic address representation.
     * The item count is capped because this runs on every reading and a list is not always small.
     * */
    static object ReadingFromPythonType_list(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var listObjectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x20);

        if (!(listObjectMemory?.Length == 0x20))
            return "Failed to read list object memory.";

        var ob_size = (long)BitConverter.ToUInt64(listObjectMemory.Value.Span[0x10..]);

        if (ob_size < 0 || 200 < ob_size)
            return $"list of {ob_size} items (not expanded)";

        var ob_item = BitConverter.ToUInt64(listObjectMemory.Value.Span[0x18..]);

        var itemsMemory = memoryReadingTools.memoryReader.ReadBytes(ob_item, (int)ob_size * 8);

        if (!(itemsMemory?.Length == (int)ob_size * 8))
            return "Failed to read list items.";

        var items = TransformMemoryContent.AsULongMemory(itemsMemory.Value);

        var itemsArray = new object[items.Length];

        for (var i = 0; i < items.Length; ++i)
            itemsArray[i] = memoryReadingTools.GetDictEntryValueRepresentation(items.Span[i]);

        return itemsArray;
    }

    /*
     * 2026-07-27 How long a string the reading will carry.
     *
     * The length comes out of the game client's memory, so a stale or misidentified pointer can
     * claim any number at all and send us into a read of that size. That is what the bound is for.
     * It is not a judgement about how much text is worth having, which is how the previous value
     * -- 0x1000, inherited from upstream with no comment since the file was written -- ended up
     * being used: the agent conversation window keeps its whole text in one "_sr.htmlstr", and the
     * mission offer pane's copy runs past 4096 characters, so the reading dropped it.
     *
     * 0x40000 characters is half a megabyte in the worst (UTF-16) case, against a whole-tree
     * reading that is already about 1.4 MB, and it still catches a garbage length by many orders
     * of magnitude.
     * */
    const int MaxReadStringLength = 0x40000;

    /*
     * 2026-07-27 What an over-long string says about itself.
     *
     * Going past the bound used to replace the value with "String too long." -- discarding the
     * readable prefix along with the tail, so the alternate UI showed an empty window rather than
     * most of a mission briefing. Truncating keeps what was read and says that it was cut, which
     * is the same honesty rule the views follow for a list they cut short.
     *
     * Deliberately not one of the "Failed to read ..." strings: `discardUnreadableText` drops
     * those, and this text is real.
     * */
    const string StringTruncationMarker = " [... truncated]";

    static object ReadingFromPythonType_str(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        return ReadPythonStringValue(address, memoryReadingTools.memoryReader, MaxReadStringLength);
    }

    /*
    Sources:
    https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/setobject.h
    https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Objects/setobject.c

    PySetObject repeats the fill/used/mask/table layout PyDictObject uses, at the same offsets, so
    the slot walk below mirrors `ReadActiveDictionaryEntriesFromDictionaryAddress`. The one
    difference is the slot itself: a `setentry` is a hash and a key with no value, so slots are two
    words wide rather than three. `table` usually points into the object's own `smalltable`, which
    needs no special handling because we follow the pointer either way.

    Elements go back through `GetDictEntryValueRepresentation`, so a set of strings reads as
    strings, and anything with no reader of its own keeps the generic address representation
    rather than being dropped.
    */
    static object ReadingFromPythonType_set(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var setMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x30);

        if (!(setMemory?.Length == 0x30))
            return "Failed to read set object memory.";

        var setMemoryAsLongMemory = TransformMemoryContent.AsULongMemory(setMemory.Value);

        var mask = setMemoryAsLongMemory.Span[4];
        var table = setMemoryAsLongMemory.Span[5];

        var numberOfSlots = (int)mask + 1;

        if (numberOfSlots < 0 || 10_000 < numberOfSlots)
        {
            //  Avoid stalling the whole reading process when a single set contains garbage.
            return "Set too large.";
        }

        var slotsMemorySize = numberOfSlots * 8 * 2;

        var slotsMemory = memoryReadingTools.memoryReader.ReadBytes(table, slotsMemorySize);

        if (!(slotsMemory?.Length == slotsMemorySize))
            return "Failed to read set slots memory.";

        var slotsMemoryAsLongMemory = TransformMemoryContent.AsULongMemory(slotsMemory.Value);

        var elements = new List<object>();

        for (var slotIndex = 0; slotIndex < numberOfSlots; ++slotIndex)
        {
            var key = slotsMemoryAsLongMemory.Span[slotIndex * 2 + 1];

            if (key == 0)
                continue;

            var element = memoryReadingTools.GetDictEntryValueRepresentation(key);

            /*
             * A slot whose element has been removed keeps pointing at the `dummy` singleton
             * setobject.c uses as a tombstone, so reading every non-zero slot reports emptied sets
             * as full of "<dummy key>". Dropping it here is what makes an empty set read as empty.
             * */
            if (element as string is "<dummy key>")
                continue;

            elements.Add(element);
        }

        return elements.ToArray();
    }

    /*
    2026-07-25 An element of a Button's "_interaction_state" set. Each is a Python enum member --
    "_name_ = disabled", "_value_ = 3", "__objclass__" an EnumMeta -- and the client keeps one
    singleton per state, so the address alone would identify it, but not readably and not across
    restarts. The instance dict sits at offset 0x10 the same way a UI node's does.

    Reading down to the bare name keeps the set a plain list of strings for everything downstream:
    a set is unordered, so the only sound question to ask of it is whether a given state is a
    member, and a list of names is exactly what that needs.

    The whole enum, read off the class's tp_dict 2026-07-25, is
    `selected | focused | disabled | pressed | hovered`. Four of those five are states a perfectly
    live control enters, so emptiness of the set means nothing -- only membership of `disabled`
    does. There is no second inert state to test for alongside it.
    */
    static object ReadingFromPythonType_InteractionState(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var objectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x18);

        if (!(objectMemory?.Length == 0x18))
            return "Failed to read InteractionState object memory.";

        var instanceDictAddress = BitConverter.ToUInt64(objectMemory.Value.Span[0x10..]);

        var dictionaryEntries = memoryReadingTools.getDictionaryEntriesWithStringKeys(instanceDictAddress);

        if (dictionaryEntries is null)
            return "Failed to read InteractionState dictionary entries.";

        if (!dictionaryEntries.TryGetValue("_name_", out var nameAddress))
            return "InteractionState carries no _name_.";

        return memoryReadingTools.GetDictEntryValueRepresentation(nameAddress);
    }

    static object ReadingFromPythonType_unicode(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var pythonObjectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x20);

        if (!(pythonObjectMemory?.Length == 0x20))
            return "Failed to read python object memory.";

        var unicode_string_length = BitConverter.ToUInt64(pythonObjectMemory.Value.Span[0x10..]);

        //  See the note on the empty case in `ReadPythonStringValue`.
        if (unicode_string_length is 0)
            return "";

        //  See `MaxReadStringLength` and `StringTruncationMarker`.
        var truncated = MaxReadStringLength < unicode_string_length;

        var charactersToRead = truncated ? MaxReadStringLength : (int)unicode_string_length;

        var stringBytesCount = charactersToRead * 2;

        var stringBytes =
            memoryReadingTools.memoryReader.ReadBytes(
                BitConverter.ToUInt64(pythonObjectMemory.Value.Span[0x18..]),
                stringBytesCount);

        if (!(stringBytes?.Length == stringBytesCount))
            return "Failed to read string bytes.";

        var stringValue = System.Text.Encoding.Unicode.GetString(stringBytes.Value.Span);

        return truncated ? stringValue + StringTruncationMarker : stringValue;
    }

    static object ReadingFromPythonType_int(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var intObjectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x18);

        if (!(intObjectMemory?.Length == 0x18))
            return "Failed to read int object memory.";

        var value = BitConverter.ToInt64(intObjectMemory.Value.Span[0x10..]);

        var asInt32 = (int)value;

        if (asInt32 == value)
            return asInt32;

        return
            new
            {
                @int = value,
                int_low32 = asInt32,
            };
    }

    static object ReadingFromPythonType_bool(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var pythonObjectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x18);

        if (!(pythonObjectMemory?.Length == 0x18))
            return "Failed to read python object memory.";

        return BitConverter.ToInt64(pythonObjectMemory.Value.Span[0x10..]) != 0;
    }

    static object ReadingFromPythonType_float(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        return ReadPythonFloatObjectValue(address, memoryReadingTools.memoryReader);
    }

    static object ReadingFromPythonType_PyColor(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var pyColorObjectMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x18);

        if (!(pyColorObjectMemory?.Length == 0x18))
            return "Failed to read pyColorObjectMemory.";

        var dictionaryAddress = BitConverter.ToUInt64(pyColorObjectMemory.Value.Span[0x10..]);

        var dictionaryEntries = memoryReadingTools.getDictionaryEntriesWithStringKeys(dictionaryAddress);

        if (dictionaryEntries is null)
            return "Failed to read dictionary entries.";

        int? readValuePercentFromDictEntryKey(string dictEntryKey)
        {
            if (!dictionaryEntries.TryGetValue(dictEntryKey, out var valueAddress))
                return null;

            var valueAsFloat = ReadPythonFloatObjectValue(valueAddress, memoryReadingTools.memoryReader);

            if (!valueAsFloat.HasValue)
                return null;

            return (int)(valueAsFloat.Value * 100);
        }

        return
            new
            {
                aPercent = readValuePercentFromDictEntryKey("_a"),
                rPercent = readValuePercentFromDictEntryKey("_r"),
                gPercent = readValuePercentFromDictEntryKey("_g"),
                bPercent = readValuePercentFromDictEntryKey("_b"),
            };
    }

    static object ReadingFromPythonType_Bunch(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var dictionaryEntries = memoryReadingTools.getDictionaryEntriesWithStringKeys(address);

        if (dictionaryEntries is null)
            return "Failed to read dictionary entries.";

        var entriesOfInterest = new List<UITreeNode.DictEntry>();

        var otherKeys = new List<string>();

        foreach (var entry in dictionaryEntries)
        {
            if (!DictEntriesOfInterestKeys.Contains(entry.Key))
            {
                otherKeys.Add(entry.Key);
                continue;
            }

            entriesOfInterest.Add(
                new UITreeNode.DictEntry(
                    key: entry.Key,
                    value: memoryReadingTools.GetDictEntryValueRepresentation(entry.Value)));
        }

        var entriesOfInterestJObject =
            new System.Text.Json.Nodes.JsonObject(
                entriesOfInterest.Select(
                    dictEntry =>
                    new KeyValuePair<string, System.Text.Json.Nodes.JsonNode?>(
                        dictEntry.key,
                        System.Text.Json.Nodes.JsonNode.Parse(SerializeMemoryReadingNodeToJson(dictEntry.value)))));

        return
            new UITreeNode.Bunch(
                entriesOfInterest: entriesOfInterestJObject,
                otherDictEntriesKeys: otherKeys);
    }

    static object ReadingFromPythonType_Link(ulong address, LocalMemoryReadingTools memoryReadingTools)
    {
        var pythonObjectTypeName = memoryReadingTools.GetPythonTypeNameFromPythonObjectAddress(address);

        var linkMemory = memoryReadingTools.memoryReader.ReadBytes(address, 0x40);

        if (linkMemory is null)
            return null;

        var linkMemoryAsLongMemory = TransformMemoryContent.AsULongMemory(linkMemory.Value);

        /*
         * 2024-05-26 observed a reference to a dictionary object at offset 6 * 4 bytes.
         * */

        var firstDictReference =
            linkMemoryAsLongMemory
            .ToArray()
            .Where(
                reference =>
                {
                    var referencedObjectTypeName =
                        memoryReadingTools.GetPythonTypeNameFromPythonObjectAddress(reference);

                    return referencedObjectTypeName is "dict";
                })
            .FirstOrDefault();

        if (firstDictReference is 0)
            return null;

        var dictEntries =
            memoryReadingTools.getDictionaryEntriesWithStringKeys(firstDictReference)
            ?.ToImmutableDictionary(
                keySelector: dictEntry => dictEntry.Key,
                elementSelector: dictEntry => memoryReadingTools.GetDictEntryValueRepresentation(dictEntry.Value));

        return
            new UITreeNode(
                pythonObjectAddress: address,
                pythonObjectTypeName: pythonObjectTypeName,
                dictEntriesOfInterest: dictEntries,
                otherDictEntriesKeys: null,
                children: null);
    }


    class MemoryReadingCache
    {
        IDictionary<ulong, string> PythonTypeNameFromPythonObjectAddress;

        IDictionary<ulong, string> PythonStringValueMaxLength4000;

        IDictionary<ulong, object> DictEntryValueRepresentation;

        public MemoryReadingCache()
        {
            PythonTypeNameFromPythonObjectAddress = new Dictionary<ulong, string>();
            PythonStringValueMaxLength4000 = new Dictionary<ulong, string>();
            DictEntryValueRepresentation = new Dictionary<ulong, object>();
        }

        public string GetPythonTypeNameFromPythonObjectAddress(ulong address, Func<ulong, string> getFresh) =>
            GetFromCacheOrUpdate(PythonTypeNameFromPythonObjectAddress, address, getFresh);

        public string GetPythonStringValueMaxLength4000(ulong address, Func<ulong, string> getFresh) =>
            GetFromCacheOrUpdate(PythonStringValueMaxLength4000, address, getFresh);

        public object GetDictEntryValueRepresentation(ulong address, Func<ulong, object> getFresh) =>
            GetFromCacheOrUpdate(DictEntryValueRepresentation, address, getFresh);

        static TValue GetFromCacheOrUpdate<TKey, TValue>(IDictionary<TKey, TValue> cache, TKey key, Func<TKey, TValue> getFresh)
        {
            if (cache.TryGetValue(key, out var fromCache))
                return fromCache;

            var fresh = getFresh(key);

            cache[key] = fresh;
            return fresh;
        }
    }

    static public UITreeNode ReadUITreeFromAddress(ulong nodeAddress, IMemoryReader memoryReader, int maxDepth) =>
        ReadUITreeFromAddress(nodeAddress, memoryReader, maxDepth, null);

    static UITreeNode ReadUITreeFromAddress(ulong nodeAddress, IMemoryReader memoryReader, int maxDepth, MemoryReadingCache cache)
    {
        cache ??= new MemoryReadingCache();

        var uiNodeObjectMemory = memoryReader.ReadBytes(nodeAddress, 0x30);

        if (!(0x30 == uiNodeObjectMemory?.Length))
            return null;

        string getPythonTypeNameFromPythonTypeObjectAddress(ulong typeObjectAddress)
        {
            var typeObjectMemory = memoryReader.ReadBytes(typeObjectAddress, 0x20);

            if (!(typeObjectMemory?.Length == 0x20))
                return null;

            var tp_name = BitConverter.ToUInt64(typeObjectMemory.Value.Span[0x18..]);

            if (memoryReader.ReadBytes(tp_name, 100) is not { } nameBytes)
                return null;

            // Expect this string to use null-termination

            int? nullTerminationIndex = null;

            for (int i = 0; i < nameBytes.Length; ++i)
            {
                if (nameBytes.Span[i] is 0)
                {
                    nullTerminationIndex = i;
                    break;
                }
            }

            if (!nullTerminationIndex.HasValue)
                return null;

            return System.Text.Encoding.ASCII.GetString(nameBytes.Span[..nullTerminationIndex.Value]);
        }

        string getPythonTypeNameFromPythonObjectAddress(ulong objectAddress)
        {
            return
                cache.GetPythonTypeNameFromPythonObjectAddress(
                    objectAddress,
                    objectAddress =>
                    {
                        var objectMemory = memoryReader.ReadBytes(objectAddress, 0x10);

                        if (!(objectMemory?.Length == 0x10))
                            return null;

                        return getPythonTypeNameFromPythonTypeObjectAddress(BitConverter.ToUInt64(objectMemory.Value.Span[8..]));
                    });
        }

        string readPythonStringValueMaxLength4000(ulong strObjectAddress)
        {
            return
                cache.GetPythonStringValueMaxLength4000(
                    strObjectAddress,
                    strObjectAddress => ReadPythonStringValue(strObjectAddress, memoryReader, 4000));
        }

        PyDictEntry[] ReadActiveDictionaryEntriesFromDictionaryAddress(ulong dictionaryAddress)
        {
            /*
            Sources:
            https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/dictobject.h
            https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Objects/dictobject.c
            */

            var dictMemory = memoryReader.ReadBytes(dictionaryAddress, 0x30);

            //  Console.WriteLine($"dictMemory is {(dictMemory is null ? "not " : "")}ok for 0x{dictionaryAddress:X}");

            if (!(dictMemory?.Length == 0x30))
                return null;

            var dictMemoryAsLongMemory = TransformMemoryContent.AsULongMemory(dictMemory.Value);

            //  var dictTypeName = getPythonTypeNameFromObjectAddress(dictionaryAddress);

            //  Console.WriteLine($"Type name for dictionary 0x{dictionaryAddress:X} is '{dictTypeName}'.");

            //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/dictobject.h#L60-L89

            var ma_fill = dictMemoryAsLongMemory.Span[2];
            var ma_used = dictMemoryAsLongMemory.Span[3];
            var ma_mask = dictMemoryAsLongMemory.Span[4];
            var ma_table = dictMemoryAsLongMemory.Span[5];

            //  Console.WriteLine($"Details for dictionary 0x{dictionaryAddress:X}: type_name = '{dictTypeName}' ma_mask = 0x{ma_mask:X}, ma_table = 0x{ma_table:X}.");

            var numberOfSlots = (int)ma_mask + 1;

            if (numberOfSlots < 0 || 10_000 < numberOfSlots)
            {
                //  Avoid stalling the whole reading process when a single dictionary contains garbage.
                return null;
            }

            var slotsMemorySize = numberOfSlots * 8 * 3;

            var slotsMemory = memoryReader.ReadBytes(ma_table, slotsMemorySize);

            //  Console.WriteLine($"slotsMemory (0x{ma_table:X}) has length of {slotsMemory?.Length} and is {(slotsMemory?.Length == slotsMemorySize ? "" : "not ")}ok for 0x{dictionaryAddress:X}");

            if (!(slotsMemory?.Length == slotsMemorySize))
                return null;

            var slotsMemoryAsLongMemory = TransformMemoryContent.AsULongMemory(slotsMemory.Value);

            var entries = new List<PyDictEntry>();

            for (var slotIndex = 0; slotIndex < numberOfSlots; ++slotIndex)
            {
                var hash = slotsMemoryAsLongMemory.Span[slotIndex * 3];
                var key = slotsMemoryAsLongMemory.Span[slotIndex * 3 + 1];
                var value = slotsMemoryAsLongMemory.Span[slotIndex * 3 + 2];

                if (key == 0 || value == 0)
                    continue;

                entries.Add(new PyDictEntry { hash = hash, key = key, value = value });
            }

            return [.. entries];
        }

        IImmutableDictionary<string, ulong> GetDictionaryEntriesWithStringKeys(ulong dictionaryObjectAddress)
        {
            var dictionaryEntries = ReadActiveDictionaryEntriesFromDictionaryAddress(dictionaryObjectAddress);

            if (dictionaryEntries is null)
                return null;

            return
                dictionaryEntries
                .Select(entry => new { key = readPythonStringValueMaxLength4000(entry.key), value = entry.value })
                .Aggregate(
                    seed: ImmutableDictionary<string, ulong>.Empty,
                    func: (dict, entry) => dict.SetItem(entry.key, entry.value));
        }

        var localMemoryReadingTools =
            new LocalMemoryReadingTools
            {
                memoryReader = memoryReader,
                getDictionaryEntriesWithStringKeys = GetDictionaryEntriesWithStringKeys,
                GetPythonTypeNameFromPythonObjectAddress = getPythonTypeNameFromPythonObjectAddress,
            };

        var pythonObjectTypeName = getPythonTypeNameFromPythonObjectAddress(nodeAddress);

        if (!(0 < pythonObjectTypeName?.Length))
            return null;

        var dictAddress = BitConverter.ToUInt64(uiNodeObjectMemory.Value.Span[0x10..]);

        var dictionaryEntries = ReadActiveDictionaryEntriesFromDictionaryAddress(dictAddress);

        if (dictionaryEntries is null)
            return null;

        var dictEntriesOfInterest = new List<UITreeNode.DictEntry>();

        var otherDictEntriesKeys = new List<string>();

        object GetDictEntryValueRepresentation(ulong valueOjectAddress)
        {
            return
                cache.GetDictEntryValueRepresentation(
                    valueOjectAddress,
                    valueOjectAddress =>
                    {
                        var value_pythonTypeName = getPythonTypeNameFromPythonObjectAddress(valueOjectAddress);

                        var genericRepresentation =
                            new UITreeNode.DictEntryValueGenericRepresentation(
                                address: valueOjectAddress,
                                pythonObjectTypeName: value_pythonTypeName);

                        if (value_pythonTypeName is null)
                            return genericRepresentation;

                        specializedReadingFromPythonType.TryGetValue(
                            value_pythonTypeName,
                            out var specializedRepresentation);

                        if (specializedRepresentation is null)
                            return genericRepresentation;

                        return specializedRepresentation(genericRepresentation.address, localMemoryReadingTools);
                    });
        }

        localMemoryReadingTools.GetDictEntryValueRepresentation = GetDictEntryValueRepresentation;

        foreach (var dictionaryEntry in dictionaryEntries)
        {
            var keyObject_type_name = getPythonTypeNameFromPythonObjectAddress(dictionaryEntry.key);

            //  Console.WriteLine($"Dict entry type name is '{keyObject_type_name}'");

            if (keyObject_type_name is not "str")
                continue;

            var keyString = readPythonStringValueMaxLength4000(dictionaryEntry.key);

            if (!DictEntriesOfInterestKeys.Contains(keyString))
            {
                otherDictEntriesKeys.Add(keyString);
                continue;
            }

            dictEntriesOfInterest.Add(
                new UITreeNode.DictEntry(
                    key: keyString,
                    value: GetDictEntryValueRepresentation(dictionaryEntry.value)));
        }

        {
            var _displayDictEntry = dictEntriesOfInterest.FirstOrDefault(entry => entry.key == "_display");

            if (_displayDictEntry is not null && (_displayDictEntry.value is bool displayAsBool))
            {
                if (!displayAsBool)
                    return null;
            }
        }

        UITreeNode[] ReadChildren()
        {
            if (maxDepth < 1)
                return null;

            //  https://github.com/Arcitectus/Sanderling/blob/b07769fb4283e401836d050870121780f5f37910/guide/image/2015-01.eve-online-python-ui-tree-structure.png

            var childrenDictEntry =
                dictEntriesOfInterest.FirstOrDefault(entry => entry.key is "children");

            if (childrenDictEntry is null)
                return null;

            var childrenEntryObjectAddress =
                ((UITreeNode.DictEntryValueGenericRepresentation)childrenDictEntry.value).address;

            //  Console.WriteLine($"'children' dict entry of 0x{nodeAddress:X} points to 0x{childrenEntryObjectAddress:X}.");

            var pyChildrenListMemory = memoryReader.ReadBytes(childrenEntryObjectAddress, 0x18);

            if (!(pyChildrenListMemory?.Length == 0x18))
                return null;

            var pyChildrenDictAddress = BitConverter.ToUInt64(pyChildrenListMemory.Value.Span[0x10..]);

            var pyChildrenDictEntries = ReadActiveDictionaryEntriesFromDictionaryAddress(pyChildrenDictAddress);

            //  Console.WriteLine($"Found {(pyChildrenDictEntries is null ? "no" : "some")} children dictionary entries for 0x{nodeAddress:X}");

            if (pyChildrenDictEntries is null)
                return null;

            var childrenEntry =
                pyChildrenDictEntries
                .FirstOrDefault(
                    dictionaryEntry =>
                    {
                        if (getPythonTypeNameFromPythonObjectAddress(dictionaryEntry.key) is not "str")
                            return false;

                        var keyString = readPythonStringValueMaxLength4000(dictionaryEntry.key);

                        return keyString == "_childrenObjects";
                    });

            //  Console.WriteLine($"Found {(childrenEntry.value == 0 ? "no" : "a")} dictionary entry for children of 0x{nodeAddress:X}");

            if (childrenEntry.value is 0)
                return null;

            if (getPythonTypeNameFromPythonObjectAddress(childrenEntry.value).Equals("PyChildrenList"))
            {
                pyChildrenListMemory = memoryReader.ReadBytes(childrenEntry.value, 0x18);

                if (!(pyChildrenListMemory?.Length == 0x18))
                    return null;

                pyChildrenDictAddress = BitConverter.ToUInt64(pyChildrenListMemory.Value.Span[0x10..]);

                pyChildrenDictEntries = ReadActiveDictionaryEntriesFromDictionaryAddress(pyChildrenDictAddress);

                if (pyChildrenDictEntries is null)
                    return null;

                childrenEntry =
                    pyChildrenDictEntries
                    .FirstOrDefault(
                        dictionaryEntry =>
                        {
                            if (getPythonTypeNameFromPythonObjectAddress(dictionaryEntry.key) is not "str")
                                return false;

                            var keyString = readPythonStringValueMaxLength4000(dictionaryEntry.key);

                            return keyString is "_childrenObjects";
                        });
            }

            var pythonListObjectMemory = memoryReader.ReadBytes(childrenEntry.value, 0x20);

            if (!(pythonListObjectMemory?.Length == 0x20))
                return null;

            //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/listobject.h

            var list_ob_size = BitConverter.ToUInt64(pythonListObjectMemory.Value.Span[0x10..]);

            if (4000 < list_ob_size)
                return null;

            var listEntriesSize = (int)list_ob_size * 8;

            var list_ob_item = BitConverter.ToUInt64(pythonListObjectMemory.Value.Span[0x18..]);

            var listEntriesMemory = memoryReader.ReadBytes(list_ob_item, listEntriesSize);

            if (!(listEntriesMemory?.Length == listEntriesSize))
                return null;

            var listEntries = TransformMemoryContent.AsULongMemory(listEntriesMemory.Value);

            //  Console.WriteLine($"Found {listEntries.Length} children entries for 0x{nodeAddress:X}: " + String.Join(", ", listEntries.Select(childAddress => $"0x{childAddress:X}").ToArray()));

            var childrenNodesBuffer = new UITreeNode[listEntries.Length];

            for (int i = 0; i < listEntries.Length; ++i)
            {
                var childAddress = listEntries.Span[i];

                var childNode =
                    ReadUITreeFromAddress(childAddress, memoryReader, maxDepth - 1, cache);

                childrenNodesBuffer[i] = childNode;
            }

            return childrenNodesBuffer;
        }

        var dictEntriesOfInterestDict = new Dictionary<string, object>();

        for (var i = 0; i < dictEntriesOfInterest.Count; ++i)
        {
            var entry = dictEntriesOfInterest[i];

            if (entry.value is UITreeNode.DictEntryValueGenericRepresentation entryValue &&
                entryValue.pythonObjectTypeName is "NoneType")
                continue;

            dictEntriesOfInterestDict[entry.key] = entry.value;
        }

        return
            new UITreeNode(
                pythonObjectAddress: nodeAddress,
                pythonObjectTypeName: pythonObjectTypeName,
                dictEntriesOfInterest: dictEntriesOfInterestDict,
                otherDictEntriesKeys: [.. otherDictEntriesKeys],
                children: ReadChildren()?.Where(child => child is not null)?.ToArray());
    }

    /*
    The client's own answer to "what kind of widget is this".

    The type *name* cannot answer it. `Button`, `TrackJobButton`, `ButtonWindow` and
    `LeftSideButtonCargo` are all buttons, while `ButtonGroup` and `ButtonWrapper` are the
    containers holding them, and no rule over the spelling separates those two sets - a
    consumer matching on substrings picks the container and never reaches the button inside.
    The inheritance does separate them, and the client already carries it: every python class
    stores its method resolution order, most derived first, ending in `object`.

    Read once per type name rather than per node: it is a fact about the class, and a reading
    holds thousands of nodes drawn from a few hundred classes.
    */
    static public IImmutableDictionary<string, IReadOnlyList<string>> ReadPythonTypeHierarchy(
        UITreeNode uiTree,
        IMemoryReader memoryReader)
    {
        var addressOfFirstNodeOfEachType =
            (uiTree?.EnumerateSelfAndDescendants() ?? [])
            .Where(node => node is not null && 0 < node.pythonObjectTypeName?.Length)
            .GroupBy(node => node.pythonObjectTypeName)
            .ToImmutableDictionary(group => group.Key, group => group.First().pythonObjectAddress);

        var hierarchy = ImmutableDictionary<string, IReadOnlyList<string>>.Empty.ToBuilder();

        foreach (var (typeName, nodeAddress) in addressOfFirstNodeOfEachType)
        {
            if (ReadPythonTypeMroNamesFromPythonObjectAddress(nodeAddress, memoryReader) is not { } mroNames)
                continue;

            hierarchy[typeName] = mroNames;
        }

        return hierarchy.ToImmutable();
    }

    static IReadOnlyList<string> ReadPythonTypeMroNamesFromPythonObjectAddress(
        ulong objectAddress,
        IMemoryReader memoryReader)
    {
        //  ob_type, the second field of every python object.

        if (memoryReader.ReadBytes(objectAddress, 0x10) is not { Length: 0x10 } objectMemory)
            return null;

        return
            ReadPythonTypeMroNamesFromPythonTypeObjectAddress(
                BitConverter.ToUInt64(objectMemory.Span[8..]),
                memoryReader);
    }

    /*
    https://github.com/python/cpython/blob/2.7/Include/object.h

    PyTypeObject on 64-bit begins with PyObject_VAR_HEAD - ob_refcnt, ob_type, ob_size - so
    `tp_name` lands at index 3, which is the offset the rest of this file already relies on.
    Counting on from there through the slots puts `tp_mro` at index 43. `tp_mro` is a tuple of
    type objects, so it is read as one: ob_size at index 2, then the items.
    */
    const int indexOfTpMroInPythonTypeObject = 43;

    static IReadOnlyList<string> ReadPythonTypeMroNamesFromPythonTypeObjectAddress(
        ulong typeObjectAddress,
        IMemoryReader memoryReader)
    {
        var sizeToCoverTpMro = (indexOfTpMroInPythonTypeObject + 1) * 8;

        if (memoryReader.ReadBytes(typeObjectAddress, sizeToCoverTpMro) is not { } typeObjectMemory ||
            typeObjectMemory.Length != sizeToCoverTpMro)
            return null;

        var tp_mro =
            TransformMemoryContent.AsULongMemory(typeObjectMemory).Span[indexOfTpMroInPythonTypeObject];

        if (tp_mro is 0)
            return null;

        if (memoryReader.ReadBytes(tp_mro, 0x18) is not { Length: 0x18 } tupleHeaderMemory)
            return null;

        var ob_size = BitConverter.ToUInt64(tupleHeaderMemory.Span[0x10..]);

        //  Guard against reading garbage as a length: the deepest client classes are far below this.
        if (ob_size is 0 || 200 < ob_size)
            return null;

        var itemsSize = (int)ob_size * 8;

        if (memoryReader.ReadBytes(tp_mro + 0x18, itemsSize) is not { } itemsMemory ||
            itemsMemory.Length != itemsSize)
            return null;

        var items = TransformMemoryContent.AsULongMemory(itemsMemory);

        var names = new List<string>();

        for (var i = 0; i < items.Length; ++i)
        {
            if (ReadPythonTypeNameFromPythonTypeObjectAddress(items.Span[i], memoryReader) is not { } name)
                return null;

            names.Add(name);
        }

        return names;
    }

    static string ReadPythonTypeNameFromPythonTypeObjectAddress(
        ulong typeObjectAddress,
        IMemoryReader memoryReader)
    {
        if (memoryReader.ReadBytes(typeObjectAddress, 0x20) is not { Length: 0x20 } typeObjectMemory)
            return null;

        var tp_name = BitConverter.ToUInt64(typeObjectMemory.Span[0x18..]);

        if (memoryReader.ReadBytes(tp_name, 0x100) is not { } nameBytes)
            return null;

        var nameSpan = nameBytes.Span;

        for (var i = 0; i < nameSpan.Length; ++i)
        {
            if (nameSpan[i] is 0)
                return System.Text.Encoding.ASCII.GetString(nameSpan[..i]);
        }

        return null;
    }

    static string ReadPythonStringValue(ulong stringObjectAddress, IMemoryReader memoryReader, int maxLength)
    {
        //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/stringobject.h

        var stringObjectMemory = memoryReader.ReadBytes(stringObjectAddress, 0x20);

        if (!(stringObjectMemory?.Length == 0x20))
            return "Failed to read string object memory.";

        var stringObject_ob_size = BitConverter.ToUInt64(stringObjectMemory.Value.Span[0x10..]);

        if (int.MaxValue < stringObject_ob_size)
            return "String too long.";

        /*
         * 2026-07-26 An empty string is not a failure. `ReadBytes` with a count of zero returns
         * null, so without this every empty string in the reading -- an unset "_hint", the
         * "currChars" buffer of a read-only text widget -- read as "Failed to read string bytes."
         * and looked like a broken read of something present rather than an accurate read of
         * nothing.
         * */
        if (stringObject_ob_size is 0)
            return "";

        //  See `MaxReadStringLength` and `StringTruncationMarker`.
        var truncated = 0 < maxLength && (ulong)maxLength < stringObject_ob_size;

        var bytesCount = truncated ? maxLength : (int)stringObject_ob_size;

        var stringBytes = memoryReader.ReadBytes(stringObjectAddress + 8 * 4, bytesCount);

        if (!(stringBytes?.Length == bytesCount))
            return "Failed to read string bytes.";

        var stringValue = System.Text.Encoding.ASCII.GetString(stringBytes.Value.Span);

        return truncated ? stringValue + StringTruncationMarker : stringValue;
    }

    static double? ReadPythonFloatObjectValue(ulong floatObjectAddress, IMemoryReader memoryReader)
    {
        //  https://github.com/python/cpython/blob/362ede2232107fc54d406bb9de7711ff7574e1d4/Include/floatobject.h

        var pythonObjectMemory = memoryReader.ReadBytes(floatObjectAddress, 0x20);

        if (pythonObjectMemory?.Length is not 0x20)
            return null;

        return BitConverter.ToDouble(pythonObjectMemory.Value.Span[0x10..]);
    }

    static public string SerializeMemoryReadingNodeToJson(object obj) =>
        System.Text.Json.JsonSerializer.Serialize(obj, MemoryReadingJsonSerializerOptions);

    static public System.Text.Json.JsonSerializerOptions MemoryReadingJsonSerializerOptions =>
        new()
        {
            Converters =
            {
                //  Support common JSON parsers: Wrap large integers in a string to work around limitations there. (https://discourse.elm-lang.org/t/how-to-parse-a-json-object/4977)
                new JavaScript.Int64JsonConverter(),
                new JavaScript.UInt64JsonConverter()
            }
        };
}
