using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;

namespace BnkExtractor.BnkExtr
{
    public static class BnkParser
    {
        public static uint Swap32(uint dword)
        {
            return BitConverter.ToUInt32(BitConverter.GetBytes(dword).Reverse().ToArray());
        }

        public static bool ReadContent<T>(BinaryReader file, ref T structure) where T : IReadable
        {
            if (file.BaseStream.Position + structure.GetByteSize() > file.BaseStream.Length)
                return false;
            structure.Read(file);
            return true;
        }

        public static string CreateOutputDirectory(string bnk_filename)
        {
            var directory = Path.Combine(Path.GetDirectoryName(bnk_filename), Path.GetFileNameWithoutExtension(bnk_filename));
            Directory.CreateDirectory(directory);
            return directory;
        }

        /// <summary>
        /// Extracts a Wwise *.BNK File
        /// </summary>
        /// <param name="bnkFilepath">The path to the bnk file to test</param>
        /// <param name="swapByteOrder">Swap byte order (use it for unpacking 'Army of Two')</param>
        /// <param name="noDirectory">Create no additional directory for the *.wem files</param>
        /// <param name="dumpObjectsTxt">Generate an objects.txt file with the extracted object data</param>
        internal static void Parse(string bnkFilepath, bool swapByteOrder, bool noDirectory, bool dumpObjectsTxt)
        {
            using var bnkReader = new BinaryReader(File.OpenRead(bnkFilepath));
            var files = new List<Index>();
            var outputDirectory = Path.GetDirectoryName(bnkFilepath);

            if (!noDirectory)
            {
                outputDirectory = CreateOutputDirectory(bnkFilepath);
            }

            long dataOffset = CoreParse(bnkReader, outputDirectory, swapByteOrder, dumpObjectsTxt, ref files, out var eventToMediaIds);

            // Extract WEM files
            if (dataOffset == 0U || files.Count == 0)
            {
                Logger.LogError("No WEM files discovered to be extracted");
                return;
            }

            Logger.LogVerbose($"Found {files.Count} WEM files");
            Logger.LogVerbose("Start extracting...");

            foreach (Index index in files)
            {
                if (swapByteOrder)
                {
                    index.size = Swap32(index.size);
                    index.offset = Swap32(index.offset);
                }

                bnkReader.BaseStream.Position = dataOffset + index.offset;
                byte[] data = bnkReader.ReadBytes((int)index.size);
                string wemFilepath = Path.Combine(outputDirectory, $"{index.id}.wem");
                File.WriteAllBytes(wemFilepath, data);
                //Logger.LogVerbose(wem_filename);
            }

            Logger.LogVerbose($"Files were extracted to: {outputDirectory}");
        }

        /// <summary>
        /// Extracts a Wwise *.BNK File to memory
        /// </summary>
        /// <param name="bnkFilepath">The path to the bnk file to test</param>
        /// <param name="swapByteOrder">Swap byte order (use it for unpacking 'Army of Two')</param>
        internal static (Dictionary<uint, MemoryStream> wemData, Dictionary<uint, uint> mediaToEvent) ParseToMemory(string bnkFilepath, bool swapByteOrder, bool noDirectory, bool dumpObjectsTxt)
        {
            using var bnkReader = new BinaryReader(File.OpenRead(bnkFilepath));
            var files = new List<Index>();
            var outputDirectory = Path.GetDirectoryName(bnkFilepath);

            if (!noDirectory)
            {
                outputDirectory = CreateOutputDirectory(bnkFilepath);
            }

            long dataOffset = CoreParse(bnkReader, outputDirectory, swapByteOrder, dumpObjectsTxt, ref files, out var eventToMediaIds);

            var wemDataMap = new Dictionary<uint, MemoryStream>();
            var mediaToEvent = new Dictionary<uint, uint>();

            // Extract WEM files
            if (dataOffset == 0U || files.Count == 0)
            {
                Logger.LogError("No WEM files discovered to be extracted");
                return (wemDataMap, mediaToEvent);
            }

            foreach (var (eventId, mediaIds) in eventToMediaIds)
                foreach (uint mediaId in mediaIds)
                    mediaToEvent.TryAdd(mediaId, eventId);


            Logger.LogInfo($"Found {files.Count} WEM files");
            Logger.LogInfo("Start extracting...");

            foreach (Index index in files)
            {
                if (swapByteOrder)
                {
                    index.size = Swap32(index.size);
                    index.offset = Swap32(index.offset);
                }

                bnkReader.BaseStream.Position = dataOffset + index.offset;
                byte[] data = bnkReader.ReadBytes((int)index.size);
                wemDataMap.Add(index.id, new MemoryStream(data));
                //Logger.LogVerbose(wem_filename);
            }

            Logger.LogInfo($"Files were extracted to memory");
            return (wemDataMap, mediaToEvent);
        }



        /// <summary>
        /// Builds a mapping from event name → list of WEM IDs using the provided event table.
        /// event_table: dict of event_name → event_id (uint)
        /// Returns: dict of event_name → list of WEM IDs
        /// </summary>
        public static Dictionary<string, List<uint>> BuildEventToWemMap(
            string bnkFilepath,
            Dictionary<string, uint> eventTable,
            bool swapByteOrder = false)
        {
            // Step 1: Parse HIRC to build the full resolution chain
            using var reader = new BinaryReader(File.OpenRead(bnkFilepath));

            // action_id → sound object id (from CAkActionPlay.idExt)
            var actionToSound = new Dictionary<uint, uint>();
            // sound object id → media/WEM id (from CAkSound)
            var soundToMedia = new Dictionary<uint, uint>();
            // event object id → list of action_ids (from CAkEvent)
            var eventToActions = new Dictionary<uint, List<uint>>();

            var contentSection = new Section();
            var bankHeader = new BankHeader();

            while (ReadContent(reader, ref contentSection))
            {
                long sectionPosition = reader.BaseStream.Position;

                if (swapByteOrder)
                    contentSection.size = Swap32(contentSection.size);

                if (contentSection.sign == "BKHD")
                {
                    ReadContent(reader, ref bankHeader);
                    reader.BaseStream.Position += contentSection.size - BankHeader.GetDataSize();
                }
                else if (contentSection.sign == "HIRC")
                {
                    uint objectCount = reader.ReadUInt32();

                    for (var i = 0U; i < objectCount; ++i)
                    {
                        ObjectType oType = (ObjectType)reader.ReadSByte();
                        uint oSize = reader.ReadUInt32();
                        long dataStart = reader.BaseStream.Position;
                        uint oId = reader.ReadUInt32();

                        if (oType == ObjectType.Event) // 0x04
                        {
                            var actionIds = new List<uint>();
                            uint actionCount = (bankHeader.version >= 134)
                                ? reader.ReadByte()
                                : reader.ReadUInt32();

                            for (var j = 0U; j < actionCount; ++j)
                                actionIds.Add(reader.ReadUInt32());

                            eventToActions[oId] = actionIds;
                        }
                        else if (oType == ObjectType.EventAction) // 0x03 = CAkActionPlay
                        {
                            // Layout from dataStart (after ulID u32):
                            //   u16 ulActionType  (+0)
                            //   u8  idExt_hi      (+2)  — scope byte
                            //   u8  idExt_type    (+3)  — action type byte  
                            //   u32 idExt         (+4)  ← target sound object ID
                            // But wwiser shows: offset from dataStart:
                            //   +0  u32 ulID   (already read as oId)
                            //   +4  u16 ulActionType
                            //   +6  u8  scope
                            //   +7  u8  action type
                            //   +8  u32 idExt  ← this is the sound/container object id
                            reader.BaseStream.Position = dataStart + 8; // skip ulID(4) + ulActionType(2) + scope(1) + actionType(1)
                            uint targetSoundId = reader.ReadUInt32();
                            actionToSound[oId] = targetSoundId;
                        }
                        else if (oType == ObjectType.SoundEffectOrVoice) // 0x02 = CAkSound
                        {
                            // Layout from dataStart (after ulID u32):
                            //   +0  u32 ulID          (already read as oId)
                            //   +4  u32 unknown/flags
                            //   +8  u8  pluginType
                            //   +9  u32 sourceID (= media/WEM id)
                            // Wwise SDK / wwiser confirmed offset: skip 4 bytes of flags, 1 byte pluginType
                            reader.BaseStream.Position = dataStart + 4; // skip ulID(4)
                            reader.ReadUInt32();                         // skip AkMediaInformation.uFileID or similar flags field
                            reader.ReadByte();                           // skip uInMemoryMediaSize or plugin type byte
                            uint mediaId = reader.ReadUInt32();          // sourceID = WEM file id

                            soundToMedia[oId] = mediaId;
                            Logger.LogVerbose($"Sound {oId} → Media {mediaId}");
                        }

                        reader.BaseStream.Position = dataStart + oSize;
                    }
                }
                else
                {
                    // Skip all other sections
                }

                reader.BaseStream.Position = sectionPosition + contentSection.size;
            }

            // Step 2: Walk the chain for each named event
            // event_name → event_id → action_ids → sound_ids → media_ids
            var result = new Dictionary<string, List<uint>>();

            foreach (var (eventName, eventId) in eventTable)
            {
                var wemIds = new List<uint>();

                if (!eventToActions.TryGetValue(eventId, out var actionIds))
                {
                    Logger.LogError($"Event '{eventName}' (id={eventId}) not found in HIRC");
                    result[eventName] = wemIds;
                    continue;
                }

                foreach (uint actionId in actionIds)
                {
                    if (!actionToSound.TryGetValue(actionId, out uint soundId))
                    {
                        Logger.LogVerbose($"  Action {actionId} → no CAkActionPlay found");
                        continue;
                    }

                    if (!soundToMedia.TryGetValue(soundId, out uint mediaId))
                    {
                        Logger.LogVerbose($"  Sound {soundId} → no CAkSound found (may be a container)");
                        continue;
                    }

                    wemIds.Add(mediaId);
                    Logger.LogVerbose($"  {eventName} → action {actionId} → sound {soundId} → {mediaId}.wem");
                }

                result[eventName] = wemIds;
            }

            return result;
        }


        private static long CoreParse(BinaryReader bnkReader, string outputDirectory, bool swapByteOrder, bool dumpObjectsTxt, ref List<Index> files, out Dictionary<uint, List<uint>> eventToMediaIds)
        {
            long dataOffset = 0;
            var contentSection = new Section();
            var bankHeader = new BankHeader();
            var objects = new List<Object>();
            var eventObjects = new SortedDictionary<uint, EventObject>();
            var eventActionObjects = new SortedDictionary<uint, EventActionObject>();

            // NEW: chain resolution maps
            var actionToSound = new Dictionary<uint, uint>();   // actionId → soundObjectId
            var soundToMedia = new Dictionary<uint, uint>();    // soundObjectId → mediaId (WEM)
            eventToMediaIds = new Dictionary<uint, List<uint>>();

            while (ReadContent(bnkReader, ref contentSection))
            {
                long sectionPosition = bnkReader.BaseStream.Position;

                if (swapByteOrder)
                {
                    contentSection.size = Swap32(contentSection.size);
                }

                if (contentSection.sign == "BKHD")
                {
                    ReadContent(bnkReader, ref bankHeader);
                    bnkReader.BaseStream.Position += contentSection.size - BankHeader.GetDataSize();

                    Logger.LogVerbose($"Wwise Bank Version: {bankHeader.version}");
                    Logger.LogVerbose($"Bank ID: {bankHeader.id}");
                }
                else if (contentSection.sign == "INIT")
                {
                    Logger.LogVerbose("INIT section:");
                    int count = bnkReader.ReadInt32();
                    for (int i = 0; i < count; i++)
                    {
                        ushort value1 = bnkReader.ReadUInt16();
                        ushort value2 = bnkReader.ReadUInt16();
                        uint value3 = bnkReader.ReadUInt32();
                        string parameter = bnkReader.ReadStringToNull();
                        Logger.LogVerbose($"\t{value1}\t{value2}\t{value3}\t{parameter}");
                    }
                }
                else if (contentSection.sign == "DIDX")
                {
                    // Read file indices
                    for (var i = 0U; i < contentSection.size; i += (uint)Index.GetDataSize())
                    {
                        var contentIndex = new Index();
                        ReadContent(bnkReader, ref contentIndex);
                        files.Add(contentIndex);
                    }
                }
                else if (contentSection.sign == "DATA")
                {
                    dataOffset = bnkReader.BaseStream.Position;
                }
                else if (contentSection.sign == "HIRC")
                {
                    uint objectCount = bnkReader.ReadUInt32();

                    for (var i = 0U; i < objectCount; ++i)
                    {
                        ObjectType oType = (ObjectType)bnkReader.ReadSByte();
                        uint oSize = bnkReader.ReadUInt32();
                        long dataStart = bnkReader.BaseStream.Position;
                        uint oId = bnkReader.ReadUInt32();


                        if (oType == ObjectType.Event)
                        {
                            var @event = new EventObject();
                            @event.action_count = (bankHeader.version >= 134)
                                ? bnkReader.ReadByte()
                                : bnkReader.ReadUInt32();

                            for (var j = 0U; j < @event.action_count; ++j)
                                @event.action_ids.Add(bnkReader.ReadUInt32());

                            eventObjects[oId] = @event;
                        }
                        else if (oType == ObjectType.EventAction)
                        {
                            var eventAction = new EventActionObject();

                            eventAction.scope = (EventActionScope)bnkReader.ReadSByte();
                            eventAction.action_type = (EventActionType)bnkReader.ReadSByte();
                            eventAction.game_object_id = bnkReader.ReadUInt32();

                            // NEW: store the target sound object id
                            // game_object_id IS the idExt/target for CAkActionPlay
                            actionToSound[oId] = eventAction.game_object_id;

                            bnkReader.BaseStream.Position += 1;
                            eventAction.parameter_count = bnkReader.ReadByte();

                            for (int j = 0; j < eventAction.parameter_count; ++j)
                            {
                                eventAction.parameters_types.Add((EventActionParameterType)bnkReader.ReadSByte());
                            }
                            for (var j = 0U; j < (uint)eventAction.parameter_count; ++j)
                            {
                                eventAction.parameters.Add(bnkReader.ReadSByte());
                            }

                            bnkReader.BaseStream.Position += 1;
                            bnkReader.BaseStream.Position += oSize - 13 - eventAction.parameter_count * 2;

                            eventActionObjects[oId] = eventAction;
                        }
                        else if (oType == ObjectType.SoundEffectOrVoice)
                        {
                            // NEW: read the media id from CAkSound
                            // dataStart is after the type+size bytes, oId already read (+4)
                            // skip 4 bytes flags, 1 byte plugin type, then read sourceId
                            bnkReader.BaseStream.Position = dataStart + 4;
                            bnkReader.ReadUInt32(); // skip flags
                            bnkReader.ReadByte();   // skip plugin type byte
                            uint mediaId = bnkReader.ReadUInt32();
                            soundToMedia[oId] = mediaId;
                            Logger.LogVerbose($"Sound {oId} → Media {mediaId}");
                        }

                        bnkReader.BaseStream.Position = dataStart + oSize;
                        var obj = new Object { id = oId, type = oType, size = oSize };
                        objects.Add(obj);
                    }
                }
                else if (contentSection.sign == "PLAT")
                {
                    Logger.LogVerbose("PLAT section:");
                    uint value = bnkReader.ReadUInt32();
                    string platform = bnkReader.ReadStringToNull();
                    Logger.LogVerbose($"\t{value}");
                    Logger.LogVerbose($"\t{platform}");
                }
                else if (contentSection.sign == "ENVS")
                {
                    // Not sure what this section is for
                    // I found it in an Init.bnk file
                    if (contentSection.size != 168)
                    {
                        Logger.LogVerbose($"ENVS section is {contentSection.size} not 168 bytes. Skipping read for this section...");
                        Logger.LogVerbose($"\tAddress: 0x{sectionPosition.ToString("X")}");
                    }
                    else
                    {
                        Logger.LogVerbose("ENVS section:");
                        for (int i = 0; i < 6; i++)
                        {
                            uint mainValue = bnkReader.ReadUInt32();
                            Logger.LogVerbose($"\t{mainValue}");

                            for (int j = 0; j < 2; j++)
                            {
                                uint value1 = bnkReader.ReadUInt32();
                                uint value2 = bnkReader.ReadUInt32();
                                uint four = bnkReader.ReadUInt32();
                                Logger.LogVerbose(string.Format("\t\t{0,-12}{1,-12}{2,-12}", value1, value2, four));
                            }
                        }
                    }
                }
                else if (contentSection.sign == "STMG")
                {
                    Logger.LogVerbose("STMG section:");
                    uint value1 = bnkReader.ReadUInt32();
                    Logger.LogVerbose($"\tValue 1: {value1}");
                    uint value2 = bnkReader.ReadUInt32();
                    Logger.LogVerbose($"\tValue 2: {value2}");
                    int count1 = bnkReader.ReadInt32();
                    Logger.LogVerbose("\tArray 1:");
                    for (int i = 0; i < count1; i++)
                    {
                        uint value3a = bnkReader.ReadUInt32();
                        uint value3b = bnkReader.ReadUInt32();//usually a multiple of 250
                        uint value3c = bnkReader.ReadUInt32();//usually zero
                        Logger.LogVerbose(string.Format("\t\t{0,-12}{1,-12}{2,-12}", value3a, value3b, value3c));
                    }
                    long currentPos = bnkReader.BaseStream.Position;
                    long bytesRead = currentPos - sectionPosition;
                    long bytesRemaining = contentSection.size - bytesRead;
                    Logger.LogVerbose("\tRead Support for STMG only partially implemented");
                    Logger.LogVerbose($"\tRead: {bytesRead} bytes");
                    Logger.LogVerbose($"\tRemaining: {bytesRemaining} bytes");
                    Logger.LogVerbose($"\tCurrent Address: 0x{currentPos.ToString("X")}");
                }
                else
                {
                    //Known additional signs: STID
                    Logger.LogVerbose($"Support for {contentSection.sign} not yet implemented");
                    Logger.LogVerbose($"\tAddress: 0x{sectionPosition.ToString("X")}");
                    Logger.LogVerbose($"\tSize: {contentSection.size}");
                }

                // Seek to the end of the section
                bnkReader.BaseStream.Position = sectionPosition + contentSection.size;
            }

            // NEW: resolve full chain now that all objects are read
            foreach (var (eventId, eventObj) in eventObjects)
            {
                var mediaIds = new List<uint>();
                foreach (uint actionId in eventObj.action_ids)
                {
                    if (actionToSound.TryGetValue(actionId, out uint soundId) &&
                        soundToMedia.TryGetValue(soundId, out uint mediaId))
                    {
                        mediaIds.Add(mediaId);
                    }
                }
                if (mediaIds.Count > 0)
                    eventToMediaIds[eventId] = mediaIds;
            }

            // Reset EOF
            bnkReader.BaseStream.Position = 0;

            // Dump objects information
            if (dumpObjectsTxt)
            {
                StringBuilder sb = new StringBuilder();
                foreach (var @object in objects)
                {
                    sb.AppendLine($"Object ID: {@object.id}");

                    switch (@object.type)
                    {
                        case ObjectType.Event:
                            sb.AppendLine("\tType: Event");
                            sb.AppendLine($"\tNumber of Actions: {eventObjects[@object.id].action_count}");

                            foreach (var action_id in eventObjects[@object.id].action_ids)
                            {
                                sb.AppendLine($"\tAction ID: {action_id}");
                            }
                            break;
                        case ObjectType.EventAction:
                            sb.AppendLine("\tType: EventAction");
                            sb.AppendLine($"\tAction Scope: {(int)(eventActionObjects[@object.id].scope)}");
                            sb.AppendLine($"\tAction Type: {(int)(eventActionObjects[@object.id].action_type)}");
                            sb.AppendLine($"\tGame Object ID: {(int)(eventActionObjects[@object.id].game_object_id)}");
                            sb.AppendLine($"\tNumber of Parameters: {(int)(eventActionObjects[@object.id].parameter_count)}");

                            for (var j = 0; j < eventActionObjects[@object.id].parameter_count; ++j)
                            {
                                sb.AppendLine($"\tParameter Type: {(int)(eventActionObjects[@object.id].parameters_types[j])}");
                                sb.AppendLine($"\tParameter: {(int)(eventActionObjects[@object.id].parameters[j])}");
                            }
                            break;
                        default:
                            sb.AppendLine($"\tType: {(int)@object.type}");
                            break;
                    }
                }
                string objectFilepath = Path.Combine(outputDirectory, "objects.txt");
                File.WriteAllText(objectFilepath, sb.ToString());

                Logger.LogVerbose($"Objects file was written to: {objectFilepath}");
            }

            return dataOffset;
        }
    }
}