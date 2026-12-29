using RockSnifferLib.RSHelpers.NoteData;
using RockSnifferLib.SysHelpers;
using System;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RockSnifferLib.RSHelpers
{
    public class RSMemoryReader
    {
        private RSMemoryReadout readout = new RSMemoryReadout();
        private RSMemoryReadout prevReadout = new RSMemoryReadout();

        //Process handles
        private readonly Process rsProcess;
        private readonly RSEdition edition;
        private readonly IntPtr rsProcessHandle;

        /// <summary>
        /// 
        /// </summary>
        /// <param name="rsProcess"></param>
        /// <param name="edition"></param>
        public RSMemoryReader(Process rsProcess, RSEdition edition)
        {
            this.rsProcess = rsProcess;
            this.edition = edition;

            rsProcessHandle = rsProcess.Handle;
        }

        /// <summary>
        /// Sets the enumerate flag to 1, causing rocksmith to start enumerating
        /// </summary>
        public void TriggerEnumeration()
        {
            IntPtr addr = FollowPointers(MemoryOffsets.GetEnumerationFlagPointer(edition));

            MemoryHelper.WriteBytesToMemory(rsProcessHandle, addr, new byte[] { 0x01 });
        }

        /// <summary>
        /// Read song timer and note data from memory
        /// </summary>
        /// <returns></returns>
        public RSMemoryReadout DoReadout()
        {
            // SONG ID
            //
            // Seems to be a zero terminated string in the format: Play_SONGID_Preview
            string preview_name = MemoryHelper.ReadStringFromMemory(rsProcessHandle, FollowPointers(MemoryOffsets.GetSongIdPointer(edition)));

            //If there was string in memory
            if (preview_name != null)
            {
                //Verify Play_ prefix and _Preview or _Invalid suffix
                //_Invalid suffix is applied to all song previews, and replaces _Preview, when a RSMods user has the "Disable Song Preview" mod enabled.
                //_Invalid is used to prevent the song preview from being played in-game, but in this case we want to know when that event is triggered.
                if (preview_name.StartsWith("Play_") && (preview_name.EndsWith("_Preview") || preview_name.EndsWith("_Invalid")))
                {
                    //Remove Play_ prefix and _Preview or _Invalid suffix
                    string song_id = preview_name.Substring(5, preview_name.Length - 13);

                    // readout persists between polls, so drop the previous song's arrangement
                    if (readout.songID != song_id)
                    {
                        readout.arrangementID = null;
                    }

                    //Assign to readout
                    readout.songID = song_id;
                }
            }

            // SONG TIMER
            ReadSongTimer(FollowPointers(MemoryOffsets.GetSongTimerPointer(edition)));

            // GAME STAGE: read before the arrangement ID, which picks its pointer by game stage
            string game_stage = MemoryHelper.ReadStringFromMemory(rsProcessHandle, FollowPointers(MemoryOffsets.GetCurrentMenuPointer(edition)));

            //If we got a game stage
            if (game_stage != null)
            {
                //Verify that it is at least 4 characters long, to filter out more garbage
                if (game_stage.Length >= 4)
                {
                    readout.gameStage = game_stage;
                }
            }

            // MODE: the plain "tuner" stage opens from any mode, so it keeps the previous one
            if (!string.Equals(readout.gameStage, "tuner", StringComparison.OrdinalIgnoreCase))
            {
                readout.mode = DeriveModeFromGameStage(readout.gameStage);
            }

            // ARRANGEMENT ID: the hash isn't set in Nonstop Play, so Learn a Song and Nonstop
            // read the loaded arrangement GUID. Invalid reads keep the previous value.
            bool usePlayArrIDChain = readout.gameStage == "las_game"
                                  || readout.gameStage == "las_pause"
                                  || readout.gameStage == "nonstopplaygame"
                                  || readout.gameStage == "nsp_pause";

            string resolved_arrangement_id;
            if (usePlayArrIDChain)
            {
                resolved_arrangement_id = ReadGuidFromMemory(
                    FollowPointers(MemoryOffsets.GetPlayArrIDPointer(edition)));
            }
            else
            {
                resolved_arrangement_id = MemoryHelper.ReadStringFromMemory(
                    rsProcessHandle,
                    FollowPointers(MemoryOffsets.GetArrangementHashPointer(edition)));
            }

            if (usePlayArrIDChain && !IsValidArrangementHash(resolved_arrangement_id))
            {
                resolved_arrangement_id = MemoryHelper.ReadStringFromMemory(
                    rsProcessHandle, FollowPointers(MemoryOffsets.GetArrangementHashPointer(edition)));
            }

            if (IsValidArrangementHash(resolved_arrangement_id))
            {
                readout.arrangementID = resolved_arrangement_id;
            }

            // CURRENT PATH
            IntPtr pathAddr = FollowPointers(MemoryOffsets.GetCurrentPathPointer(edition));
            if (pathAddr != IntPtr.Zero)
            {
                byte pathByte = MemoryHelper.ReadByteFromMemory(rsProcessHandle, pathAddr);
                readout.currentPath = pathByte switch
                {
                    0x01 => RSPath.Lead,
                    0x02 => RSPath.Rhythm,
                    0x04 => RSPath.Bass,
                    _ => RSPath.Unknown
                };
            }

            // PAUSE MENU
            IntPtr pauseModeAddr = FollowPointers(MemoryOffsets.GetPauseMenuModePointer(edition));
            if (pauseModeAddr != IntPtr.Zero)
            {
                byte modeByte = MemoryHelper.ReadByteFromMemory(rsProcessHandle, pauseModeAddr);
                readout.pauseMenuMode = modeByte switch
                {
                    0 => PauseMenuMode.None,
                    1 => PauseMenuMode.SubOverlay,
                    2 => PauseMenuMode.TopOverlay,
                    _ => PauseMenuMode.Unknown
                };
            }

            // NOTE DATA
            //
            // For learn a song:
            //Candidate #1: FollowPointers(0x00F5C5AC, new int[] {0xB0, 0x18, 0x4, 0x84, 0x0})
            //Candidate #2: FollowPointers(0x00F5C4CC, new int[] {0x5F0, 0x18, 0x4, 0x84, 0x0})
            //
            // For score attack:
            //Candidate #1: FollowPointers(0x00F5C5AC, new int[] { 0xB0, 0x18, 0x4, 0x4C, 0x0 })
            //Candidate #2: FollowPointers(0x00F5C4CC, new int[] { 0x5F0, 0x18, 0x4, 0x4C, 0x0 })

            //If note data is not valid, try the next mode
            //Learn a song
            if (!ReadNoteData(FollowPointers(MemoryOffsets.GetLearnASongNoteDataPointer(edition))))
            {
                //Score attack
                ReadScoreAttackNoteData(FollowPointers(MemoryOffsets.GetScoreAttackNoteDataPointer(edition)));
            }

            ReadRemasteredClock();
            //Copy over everything when a song is running
            if (readout.songTimer > 0)
            {
                readout.CopyTo(ref prevReadout);
            }

            //Always copy over important fields
            prevReadout.songID = readout.songID;
            prevReadout.gameStage = readout.gameStage;
            prevReadout.songTimer = readout.songTimer;

            // These are valid outside of songs too
            prevReadout.currentPath = readout.currentPath;
            prevReadout.pauseMenuMode = readout.pauseMenuMode;
            prevReadout.mode = readout.mode;
            prevReadout.arrangementID = readout.arrangementID;
            prevReadout.playheadLocated = readout.playheadLocated;
            prevReadout.clockPaused = readout.clockPaused;

            return prevReadout;
        }

        // Filters out garbage reads while a song loads
        private static bool IsValidArrangementHash(string s)
        {
            if (string.IsNullOrEmpty(s) || s.Length != 32 ||
                s == "00000000000000000000000000000000")
            {
                return false;
            }
            for (int i = 0; i < s.Length; i++)
            {
                char c = s[i];
                if (!((c >= '0' && c <= '9') ||
                      (c >= 'A' && c <= 'F') ||
                      (c >= 'a' && c <= 'f')))
                {
                    return false;
                }
            }
            return true;
        }

        private static RSMode DeriveModeFromGameStage(string gameStage)
        {
            if (string.IsNullOrEmpty(gameStage))
            {
                return RSMode.UNKNOWN;
            }

            string gs = gameStage.ToLowerInvariant();

            switch (gs)
            {
                case "learnasong":
                case "las_songs":
                case "las_options":
                case "las_tuner":
                case "las_game":
                case "las_pause":
                case "las_songreview":
                    return RSMode.LEARNASONG;

                case "scoreattack":
                case "panel_bib":
                case "scoreattack_presongtuner":
                case "sa_game":
                case "sa_pause":
                case "sa_songreview":
                    return RSMode.SCOREATTACK;

                case "gcpre":
                case "gcade":
                case "gcade_game":
                case "guitarcade_tuner":
                    return RSMode.GUITARCADE;

                case "nonstopplay":
                case "nsp_main":
                case "nonstopplayhub":
                case "nsp_tuner":
                case "nonstopplaygame":
                case "nsp_pause":
                    return RSMode.NONSTOPPLAY;

                case "getuner":
                case "pregametuner":
                    return RSMode.LESSONS;

                case "split_game":
                    return RSMode.MULTIPLAYER;

                case "titlescreen":
                case "profileselect":
                case "main":
                case "mainmenu":
                case "statsmenu":
                case "shop":
                case "contentpanelchord":
                case "sidelist":
                    return RSMode.MENU;
            }

            if (gs.StartsWith("gc_")) return RSMode.GUITARCADE;
            if (gs.StartsWith("sm_")) return RSMode.SESSION;
            if (gs.StartsWith("ge_")) return RSMode.LESSONS;
            if (gs.StartsWith("mp_") || gs.StartsWith("duet_") || gs.StartsWith("h2h_")) return RSMode.MULTIPLAYER;
            if (gs.StartsWith("tonedesigner")) return RSMode.MENU;

            return RSMode.UNKNOWN;
        }

        private IntPtr FollowPointers((int entryAddress, int[] offsets) tuple)
        {
            return FollowPointers(tuple.entryAddress, tuple.offsets);
        }

        private IntPtr FollowPointers(int entryAddress, int[] offsets)
        {
            //If the process has exited, don't try to read memory
            if (rsProcess.HasExited)
            {
                return IntPtr.Zero;
            }

            //Get base address
            IntPtr baseAddress = rsProcess.MainModule.BaseAddress;

            //Add entry address
            IntPtr finalAddress = IntPtr.Add(baseAddress, entryAddress);

            //Add offsets
            foreach (int offset in offsets)
            {
                finalAddress = MemoryHelper.FollowPointer(rsProcessHandle, finalAddress, offset);

                //If any of the offsets points to 0, return zero
                if (finalAddress.ToInt32() == offset)
                {
                    return IntPtr.Zero;
                }
            }

            //Return the final address
            return finalAddress;
        }

        private const int ClockRecordLength = 192;
        private static readonly byte[] ClockSignature = [0, 0, 0xc0, 0x3f, 1];
        private IntPtr clockAddress;
        private string clockSongID;
        private readonly byte[] clockRecord = new byte[ClockRecordLength];
        private byte[] clockRegion = [];

        private void ReadRemasteredClock()
        {
            readout.playheadLocated = false;
            readout.clockPaused = null;
            if (edition != RSEdition.Remastered || readout.gameStage is not
                ("las_game" or "las_pause" or "nonstopplaygame" or "nonstopplaypause" or
                 "nsp_game" or "nsp_pause" or "sa_game" or "sa_pause") &&
                !(readout.gameStage == "panel_bib" && clockSongID != null))
            {
                clockAddress = IntPtr.Zero;
                clockSongID = null;
                return;
            }

            if (clockSongID != readout.songID)
            {
                clockAddress = IntPtr.Zero;
                clockSongID = readout.songID;
            }

            if (clockAddress != IntPtr.Zero && ReadClock(clockAddress, out float seconds, out bool paused))
            {
                ApplyClock(seconds, paused);
                return;
            }

            clockAddress = LocateClockInTimerRegion();
            if (clockAddress != IntPtr.Zero && ReadClock(clockAddress, out seconds, out paused))
                ApplyClock(seconds, paused);
        }

        private void ApplyClock(float seconds, bool paused)
        {
            readout.songTimer = seconds;
            readout.playheadLocated = true;
            readout.clockPaused = paused;
        }

        private bool ReadClock(IntPtr address, out float seconds, out bool paused)
        {
            seconds = 0;
            paused = false;
            return Win32API.ReadProcessMemoryChecked(rsProcessHandle, address, clockRecord,
                       (UIntPtr)clockRecord.Length, out UIntPtr count) &&
                   count.ToUInt64() == (ulong)clockRecord.Length &&
                   DecodeClock(clockRecord, out seconds, out paused);
        }

        private static bool DecodeClock(ReadOnlySpan<byte> record, out float seconds, out bool paused)
        {
            seconds = 0;
            paused = false;
            if (record.Length < ClockRecordLength || !record.Slice(24, 5).SequenceEqual(ClockSignature) ||
                record[31] != 0 || record[32] != 0)
                return false;

            if (record[29] == 0 && record[30] == 1)
                paused = true;
            else if (record[29] != 1 || record[30] != 0)
                return false;

            float value = BitConverter.ToSingle(record);
            uint milliseconds = BitConverter.ToUInt32(record.Slice(4));
            if (!float.IsFinite(value) || value < 0 || Math.Abs(value - milliseconds / 1000.0) > 0.002)
                return false;

            if (BitConverter.ToSingle(record.Slice(100)) != value ||
                BitConverter.ToSingle(record.Slice(184)) != value ||
                BitConverter.ToSingle(record.Slice(188)) != value ||
                BitConverter.ToSingle(record.Slice(104)) != -1f ||
                BitConverter.ToSingle(record.Slice(108)) != -1f ||
                BitConverter.ToSingle(record.Slice(112)) != -1f)
                return false;

            seconds = value;
            return true;
        }

        private IntPtr LocateClockInTimerRegion()
        {
            // The clock records observed in Remastered lie in the same committed
            // region as the existing timer-chain root, rather than at a fixed offset.
            var (entryAddress, _) = MemoryOffsets.GetSongTimerPointer(edition);
            IntPtr root = FollowPointers(entryAddress, [0]);
            if (!ReadRegion(root, ref clockRegion, out IntPtr start))
                return IntPtr.Zero;

            ReadOnlySpan<byte> bytes = clockRegion;
            IntPtr match = IntPtr.Zero;
            int cursor = 0;
            while (cursor < bytes.Length)
            {
                int index = bytes.Slice(cursor).IndexOf(ClockSignature);
                if (index < 0)
                    break;
                index += cursor;
                cursor = index + 1;
                int offset = index - 24;
                if (offset < 0 || offset + ClockRecordLength > bytes.Length ||
                    (offset & 3) != 0 || !DecodeClock(bytes.Slice(offset, ClockRecordLength), out _, out _))
                    continue;
                if (match != IntPtr.Zero)
                    return IntPtr.Zero;
                match = IntPtr.Add(start, offset);
            }
            return match;
        }

        private bool ReadRegion(IntPtr address, ref byte[] buffer, out IntPtr start)
        {
            start = IntPtr.Zero;
            if (address == IntPtr.Zero ||
                Win32API.VirtualQueryEx(rsProcessHandle, address, out var region,
                    (UIntPtr)Marshal.SizeOf<Win32API.MemoryRegion>()) == UIntPtr.Zero ||
                region.State != 0x1000 || (region.Protect & 0x100) != 0 ||
                region.RegionSize.ToUInt64() > int.MaxValue)
                return false;

            int size = (int)region.RegionSize.ToUInt64();
            if (buffer.Length != size)
                buffer = new byte[size];
            start = new IntPtr((long)region.BaseAddress.ToUInt64());
            return Win32API.ReadProcessMemoryChecked(rsProcessHandle, start, buffer, region.RegionSize,
                       out UIntPtr read) && read.ToUInt64() == (ulong)buffer.Length;
        }

        private void ReadSongTimer(IntPtr timerAddress)
        {
            //Read float from memory and assign field on readout
            readout.songTimer = MemoryHelper.ReadFloatFromMemory(rsProcessHandle, timerAddress);
        }

        // Same format as the arrangement IDs in song details
        private string ReadGuidFromMemory(IntPtr address)
        {
            if (address == IntPtr.Zero)
            {
                return null;
            }

            byte[] bytes = MemoryHelper.ReadBytesFromMemory(rsProcessHandle, address, 16);
            return new Guid(bytes).ToString("N").ToUpperInvariant();
        }

        private bool ReadNoteData(IntPtr structAddress)
        {
            //Check validity
            //No null pointers
            if (structAddress == IntPtr.Zero)
            {
                return false;
            }

            //This seems to be a magic number that is at this value when the pointer is valid
            if (MemoryHelper.ReadInt32FromMemory(rsProcessHandle, IntPtr.Add(structAddress, 0x0008)) != 111000)
            {
                return false;
            }

            //Read note data
            readout.noteData = MemoryHelper.ReadStructureFromMemory<LearnASongNoteData>(rsProcessHandle, structAddress);

            return true;
        }

        private bool ReadScoreAttackNoteData(IntPtr structAddress)
        {
            //Check validity
            //No null pointers
            if (structAddress == IntPtr.Zero)
            {
                return false;
            }

            //This seems to be a magic number that is at this value when the pointer is valid
            if (MemoryHelper.ReadInt32FromMemory(rsProcessHandle, IntPtr.Add(structAddress, 0x0008)) != 111000)
            {
                return false;
            }

            //Read note data
            readout.noteData = MemoryHelper.ReadStructureFromMemory<ScoreAttackNoteData>(rsProcessHandle, structAddress);

            return true;
        }
    }
}
