using ProtoBuf;
using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using System.IO;
using System.Xml.Serialization;
using ToolCore.Session;
using ToolCore.Utils;
using static ToolCore.Definitions.ToolCoreSettings;

namespace ToolCore.Definitions
{

    #region SerialisedSettings

    [ProtoContract]
    public class ToolCoreSettings
    {
        [ProtoMember(1)] public int Version = 0;
        [ProtoMember(2)] public bool RespectPlayerMaxPCU = true;

        /// <summary>Base rate multipliers set by admins (the admin panel or this file).</summary>
        [ProtoMember(3)] public RateValues Rates;

        /// <summary>Scheduled events. Sent to admins only.</summary>
        [XmlArrayItem("Event")]
        [ProtoMember(4)] public RateEvent[] Events;

        /// <summary>The rates in effect now, worked out by the server. Sent to clients; not saved.</summary>
        [XmlIgnore]
        [ProtoMember(5)] public RateValues Effective;

        [ProtoMember(100)] public MaterialData[] Materials;

        [ProtoContract]
        public class MaterialData
        {
            [XmlAttribute][ProtoMember(1)] public string Category;
            [XmlAttribute][ProtoMember(2)] public float Hardness;

            public static MaterialData[] Default()
            {
                return new MaterialData[]
                {
                    new MaterialData { Category = "Sand", Hardness = 0.75f },
                    new MaterialData { Category = "Snow", Hardness = 0.8f },
                    new MaterialData { Category = "Grass", Hardness = 0.85f },
                    new MaterialData { Category = "Soil", Hardness = 0.9f },
                    new MaterialData { Category = "Ice", Hardness = 0.95f },
                    new MaterialData { Category = "Rock", Hardness = 1f },
                    new MaterialData { Category = "Ore", Hardness = 1f },
                };
            }
        }
    }


    #endregion

    internal class Settings
    {
        internal const string CONFIG_FILE = "ToolCore.cfg";
        /// <summary>The admin's file as read at load, while it is left as it is because no copy of it could be saved</summary>
        private string _keptText;
        /// <summary>The file was there at load but could not be read: it is left as it is until a copy of it can be kept</summary>
        private bool _fileUnread;
        /// <summary>ToolCore.cfg's bytes as read, for a true copy in ToolCore.cfg.bad</summary>
        private byte[] _raw;
        internal const int CONFIG_VERSION = 0;

        private readonly ToolSession _session;
        internal ToolCoreSettings CoreSettings;

        internal Settings(ToolSession session)
        {
            _session = session;
        }

        internal readonly Dictionary<string, float> CategoryModifiers = new Dictionary<string, float>();

        internal void Clean()
        {
            CategoryModifiers.Clear();
        }

        /// <summary>The server's RespectPlayerMaxPCU, also on clients (which have no CoreSettings).</summary>
        internal bool RespectPlayerMaxPCU = true;

        internal void Update(ToolCoreSettings settings)
        {
            _session.Logs.WriteLine("Loaded server config.");
            CategoryModifiers.Clear();
            if (settings != null)
            {
                RespectPlayerMaxPCU = settings.RespectPlayerMaxPCU;
            }
            if (settings?.Materials == null)
                return;

            for (int i = 0; i < settings.Materials.Length; i++)
            {
                var data = settings.Materials[i];
                if (data == null || string.IsNullOrEmpty(data.Category) || !IsValidHardness(data.Hardness))
                    continue;
                CategoryModifiers[data.Category] = data.Hardness;
            }
            _session.Logs.WriteLine($"Loaded {CategoryModifiers.Count} material categories.");
        }

        internal void LoadConfigFile()
        {
            try
            {
                if (MyAPIGateway.Utilities.FileExistsInWorldStorage(CONFIG_FILE, typeof(Settings)))
                {

                    string text;
                    _fileUnread = true;
                    using (var reader = MyAPIGateway.Utilities.ReadFileInWorldStorage(CONFIG_FILE, typeof(Settings)))
                        text = reader.ReadToEnd();
                    _fileUnread = false;
                    _raw = ReadRaw();

                    ToolCoreSettings xmlData = null;
                    var badWritten = false;
                    _keptText = null;

                    try
                    {
                        xmlData = MyAPIGateway.Utilities.SerializeFromXML<ToolCoreSettings>(text);
                        // An empty file reads as nothing, without an error (a save cut off after the file was emptied)
                        if (xmlData == null)
                            throw new Exception($"{CONFIG_FILE} is empty or has no settings");
                    }
                    catch (Exception ex)
                    {
                        _session.Logs.LogException(ex);

                        // The file is replaced below: keep the admin's copy
                        // An empty file has nothing to keep (and must not replace a .bad kept from an earlier load)
                        var empty = string.IsNullOrWhiteSpace(text);
                        badWritten = empty || WriteBad(text);
                        _session.Logs.WriteLine(empty ? $"{CONFIG_FILE} is empty" : badWritten ? $"{CONFIG_FILE} could not be read; a copy was saved as {CONFIG_FILE}.bad" : $"{CONFIG_FILE} could not be read, and no copy could be saved");

                        xmlData = null;
                        if (!badWritten)
                        {
                            // No copy of the admin's file could be kept: nothing is written this time, and the file stays as it is
                            _session.Logs.WriteLine($"Running on default settings; {CONFIG_FILE} is left as it is");
                            _keptText = text;
                            CoreSettings = new ToolCoreSettings { Version = CONFIG_VERSION };
                            CorruptionCheck();
                            return;
                        }
                    }

                    if (xmlData?.Version == CONFIG_VERSION)
                    {
                        _session.Logs.WriteLine($"Found up to date config file");

                        CoreSettings = xmlData;
                        var changed = CorruptionCheck();
                        // Characters the file's encoding could not give as UTF-8 are written back as U+FFFD: that is a change too
                        var lost = LostCharacters(text);
                        if (lost)
                            _session.Logs.WriteLine($"{CONFIG_FILE} has characters that could not be read as written: save the file as UTF-8");
                        // Written again only when it differs from what the server writes; the admin's copy is kept first, as the
                        // serializer also leaves out what it does not read (a misspelt name, a comment) without an error
                        var data = MyAPIGateway.Utilities.SerializeToXML(CoreSettings);
                        if (data != text || lost)
                        {
                            if (_raw == null && text.IndexOf((char)0xFFFD) >= 0)
                            {
                                // Its bytes could not be read, and its text has lost characters already: no true copy, no write
                                _session.Logs.WriteLine($"{CONFIG_FILE} could not be copied as it is: running on its settings, the file is left as it is");
                                _keptText = text;
                                return;
                            }
                            if (!badWritten)
                            {
                                if (!WriteBad(text))
                                {
                                    _session.Logs.WriteLine($"{CONFIG_FILE} is to be written again, and no copy could be saved: running on its settings, the file is left as it is");
                                    _keptText = text;
                                    return;
                                }
                                var why = changed || lost ? "was changed at load" : "is written again in the server's form (what it does not read is left out)";
                                _session.Logs.WriteLine(_raw != null ? $"{CONFIG_FILE} {why}; the file as it was is saved as {CONFIG_FILE}.bad" : $"{CONFIG_FILE} {why}; its text as read (not its bytes) is saved as {CONFIG_FILE}.bad");
                            }
                            SaveAtLoad(text, data);
                        }
                    }
                    else
                    {
                        var versionStr = xmlData != null ? xmlData.Version.ToString() : "null";
                        _session.Logs.WriteLine($"Found config file with version {versionStr} : updating to version {CONFIG_VERSION}");
                        // Values that do not carry over are lost from the file: keep the admin's copy
                        if (!badWritten)
                        {
                            if (!WriteBad(text))
                            {
                                _session.Logs.WriteLine($"No copy could be saved: running on default settings, {CONFIG_FILE} is left as it is");
                                _keptText = text;
                                CoreSettings = new ToolCoreSettings { Version = CONFIG_VERSION };
                                CorruptionCheck();
                                return;
                            }
                            _session.Logs.WriteLine($"The file as it was is saved as {CONFIG_FILE}.bad");
                        }

                        GenerateConfig(xmlData);
                    }
                }
                else
                {
                    _session.Logs.WriteLine($"No config file found, generating...");

                    GenerateConfig();
                }
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
            }

            if (CoreSettings == null)
            {
                // Nothing could be read: run on the defaults, and leave the files as they are for the admin to look at
                _session.Logs.WriteLine($"{CONFIG_FILE} could not be loaded: running on default settings, nothing is written");
                CoreSettings = new ToolCoreSettings { Version = CONFIG_VERSION };
                CorruptionCheck();
            }
        }

        private void GenerateConfig(ToolCoreSettings oldSettings = null)
        {

            if (oldSettings != null)
            {
                RebuildConfig(oldSettings);
            }
            else
                CoreSettings = new ToolCoreSettings { Version = CONFIG_VERSION };

            CorruptionCheck();
            SaveConfig();
        }

        private void RebuildConfig(ToolCoreSettings oldSettings)
        {
            CoreSettings = new ToolCoreSettings { Version = CONFIG_VERSION };
        }

        /// <summary>Puts the settings right. True when a value, an event or a material was left out or changed.</summary>
        private bool CorruptionCheck()
        {
            var dropped = false;
            if (CoreSettings.Rates == null)
                CoreSettings.Rates = new RateValues();
            var rates = CoreSettings.Rates;
            for (int i = 0; i < RateValues.Count; i++)
            {
                var v = rates.Get(i);
                if (float.IsNaN(v) || float.IsInfinity(v) || v < RateValues.Min(i) || v > RateValues.Max(i))
                {
                    _session.Logs.WriteLine($"{CONFIG_FILE}: rate {i + 1} ({v}) is outside {RateValues.Min(i)} to {RateValues.Max(i)} and was changed");
                    dropped = true;
                }
            }
            rates.Clamp();

            if (CoreSettings.Events != null)
            {
                if (CoreSettings.Events.Length > RateSchedule.MaxEvents)
                {
                    _session.Logs.WriteLine($"{CONFIG_FILE}: {CoreSettings.Events.Length} events, at most {RateSchedule.MaxEvents} are kept");
                    dropped = true;
                }
                var events = new List<RateEvent>();
                for (int i = 0; i < CoreSettings.Events.Length && events.Count < RateSchedule.MaxEvents; i++)
                {
                    var e = CoreSettings.Events[i];
                    // What the event's repeat does not use is cleared first: it is tidied, not out of range
                    if (e != null)
                        RateSchedule.ClearUnused(e);
                    var before = e != null ? MyAPIGateway.Utilities.SerializeToXML(e) : null;
                    var error = RateSchedule.Check(e, i);
                    if (error == null && MyAPIGateway.Utilities.SerializeToXML(e) != before)
                    {
                        _session.Logs.WriteLine($"{CONFIG_FILE}: event {i + 1} ({e.Name}) had values outside what is allowed and was changed");
                        dropped = true;
                    }
                    if (error != null)
                    {
                        _session.Logs.WriteLine($"{CONFIG_FILE}: event left out: {error}");
                        dropped = true;
                        continue;
                    }
                    events.Add(e);
                }
                CoreSettings.Events = events.ToArray();
            }
            else
                CoreSettings.Events = new RateEvent[0];

            var valid = false;
            if (CoreSettings.Materials != null && CoreSettings.Materials.Length > 0)
            {
                var materials = new List<MaterialData>();
                for (int i = 0; i < CoreSettings.Materials.Length; i++)
                {
                    var data = CoreSettings.Materials[i];
                    if (string.IsNullOrEmpty(data?.Category) || !IsValidHardness(data.Hardness))
                    {
                        _session.Logs.WriteLine($"{CONFIG_FILE}: material left out: {Logs.Clean(data?.Category ?? "")} (hardness must be {MinHardness} to {MaxHardness})");
                        dropped = true;
                        continue;
                    }

                    materials.Add(data);
                }

                valid = materials.Count > 0;
                if (valid)
                    CoreSettings.Materials = materials.ToArray();
            }

            if (!valid)
                RecreateMaterials();
            return dropped;

        }

        internal const float MinHardness = 0.05f, MaxHardness = 100f;

        /// <summary>
        /// Hardness divides the drill's work: a finite number from MinHardness to MaxHardness.
        /// </summary>
        internal static bool IsValidHardness(float hardness)
        {
            return hardness >= MinHardness && hardness <= MaxHardness && !float.IsNaN(hardness);
        }

        private void RecreateMaterials()
        {
            CoreSettings.Materials = MaterialData.Default();
        }

        /// <summary>
        /// What clients get: materials and the rates in effect. Base rates and events stay on the server and with admins.
        /// </summary>
        internal ToolCoreSettings ClientView(RateValues effective)
        {
            return new ToolCoreSettings
            {
                Version = CoreSettings.Version,
                RespectPlayerMaxPCU = CoreSettings.RespectPlayerMaxPCU,
                Materials = CoreSettings.Materials,
                Effective = effective,
            };
        }

        /// <summary>
        /// A copy of the settings for an admin's panel.
        /// </summary>
        internal ToolCoreSettings AdminView()
        {
            var events = new RateEvent[CoreSettings.Events?.Length ?? 0];
            for (int i = 0; i < events.Length; i++)
                events[i] = CoreSettings.Events[i].Copy();
            var materials = new MaterialData[CoreSettings.Materials?.Length ?? 0];
            for (int i = 0; i < materials.Length; i++)
                materials[i] = new MaterialData { Category = CoreSettings.Materials[i].Category, Hardness = CoreSettings.Materials[i].Hardness };
            return new ToolCoreSettings
            {
                Version = CoreSettings.Version,
                RespectPlayerMaxPCU = CoreSettings.RespectPlayerMaxPCU,
                Rates = (CoreSettings.Rates ?? new RateValues()).Copy(),
                Events = events,
                Materials = materials,
            };
        }

        /// <summary>
        /// Server: takes rates, events and material hardness from an admin, checks them, and saves the file.
        /// Nothing changes when any part is wrong; error says which.
        /// </summary>
        internal bool TryApplyAdmin(ToolCoreSettings incoming, out string error)
        {
            error = null;
            if (incoming?.Rates == null)
            {
                error = "No rates were sent.";
                return false;
            }

            var rates = incoming.Rates.Copy();
            for (int i = 0; i < RateValues.Count; i++)
            {
                var v = rates.Get(i);
                if (float.IsNaN(v) || float.IsInfinity(v) || v < RateValues.Min(i) || v > RateValues.Max(i))
                {
                    error = "A rate is outside " + RateValues.Min(i) + " to " + RateValues.Max(i) + ".";
                    return false;
                }
            }

            var count = incoming.Events?.Length ?? 0;
            if (count > RateSchedule.MaxEvents)
            {
                error = "At most " + RateSchedule.MaxEvents + " events.";
                return false;
            }
            var events = new RateEvent[count];
            for (int i = 0; i < count; i++)
            {
                var e = incoming.Events[i]?.Copy();
                error = RateSchedule.Check(e, i);
                if (error != null)
                    return false;
                events[i] = e;
            }

            // Hardness: only categories the server has, each a positive number
            var materials = new MaterialData[CoreSettings.Materials?.Length ?? 0];
            for (int i = 0; i < materials.Length; i++)
            {
                var own = CoreSettings.Materials[i];
                materials[i] = new MaterialData { Category = own.Category, Hardness = own.Hardness };
                if (incoming.Materials == null)
                    continue;
                for (int j = 0; j < incoming.Materials.Length; j++)
                {
                    var m = incoming.Materials[j];
                    if (m == null || m.Category != own.Category)
                        continue;
                    if (!IsValidHardness(m.Hardness))
                    {
                        error = own.Category + ": hardness must be " + MinHardness + " to " + MaxHardness + ".";
                        return false;
                    }
                    materials[i].Hardness = m.Hardness;
                }
            }

            // Saved first: if the file cannot be written, nothing changes
            var next = new ToolCoreSettings
            {
                Version = CoreSettings.Version,
                RespectPlayerMaxPCU = CoreSettings.RespectPlayerMaxPCU,
                Rates = rates,
                Events = events,
                Materials = materials,
            };
            error = "The server could not write " + CONFIG_FILE + ".";
            string data;
            try
            {
                data = MyAPIGateway.Utilities.SerializeToXML(next);
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
                return false; // no file was opened
            }
            if (_fileUnread)
            {
                // The file could not be read at load: read now, to keep a copy before it is replaced
                string old = null;
                var exists = true;
                try
                {
                    exists = MyAPIGateway.Utilities.FileExistsInWorldStorage(CONFIG_FILE, typeof(Settings));
                    if (exists)
                    {
                        using (var reader = MyAPIGateway.Utilities.ReadFileInWorldStorage(CONFIG_FILE, typeof(Settings)))
                            old = reader.ReadToEnd();
                        _raw = ReadRaw();
                    }
                }
                catch (Exception ex)
                {
                    _session.Logs.LogException(ex);
                }
                if (exists && old == null)
                {
                    error = "The server could not read " + CONFIG_FILE + ", so it was not replaced: check the file.";
                    return false;
                }
                _fileUnread = false;
                if (!string.IsNullOrWhiteSpace(old))
                    _keptText = old;
            }
            if (_keptText != null)
            {
                // The admin's file was left as it is at load, as no copy of it could be saved: a copy first, or no change.
                // A true copy needs its bytes when its text has lost characters (not UTF-8)
                if (_raw == null)
                    _raw = ReadRaw();
                if (_raw == null && _keptText.IndexOf((char)0xFFFD) >= 0)
                {
                    error = "The server could not copy " + CONFIG_FILE + " byte for byte, so it was not replaced: save it as UTF-8 or remove it.";
                    return false;
                }
                if (!WriteBad(_keptText))
                {
                    error = "The server could not save a copy of " + CONFIG_FILE + " as " + CONFIG_FILE + ".bad, so the file was not replaced.";
                    return false;
                }
                _session.Logs.WriteLine($"{CONFIG_FILE} as it was at load is saved as {CONFIG_FILE}.bad");
                _keptText = null;
                _raw = null;
            }
            if (!WriteQuiet(CONFIG_FILE, data))
            {
                // The write may have cut the file off: it gets the settings in effect again
                RestoreQuiet();
                return false;
            }
            error = null;
            CoreSettings = next;
            return true;
        }

        /// <summary>
        /// Writes the settings to ToolCore.cfg, the only settings file. Serialised before the file is opened, so a failure there
        /// changes nothing.
        /// </summary>
        private void SaveConfig(ToolCoreSettings settings = null)
        {
            var data = MyAPIGateway.Utilities.SerializeToXML(settings ?? CoreSettings);
            using (var writer = MyAPIGateway.Utilities.WriteFileInWorldStorage(CONFIG_FILE, typeof(Settings)))
                writer.Write(data);
        }

        /// <summary>
        /// Saves the admin's file as ToolCore.cfg.bad: byte for byte when its bytes could be read (the text is read as UTF-8, so
        /// another encoding's characters would not survive the text), else the text.
        /// </summary>
        private bool WriteBad(string text)
        {
            if (_raw == null)
            {
                // Without its bytes, a text that has lost characters is no copy of the file: none is made, so it is not replaced
                if (text.IndexOf((char)0xFFFD) >= 0)
                {
                    _session.Logs.WriteLine($"{CONFIG_FILE} could not be copied byte for byte");
                    return false;
                }
                return WriteQuiet(CONFIG_FILE + ".bad", text);
            }
            try
            {
                using (var writer = MyAPIGateway.Utilities.WriteBinaryFileInWorldStorage(CONFIG_FILE + ".bad", typeof(Settings)))
                    writer.Write(_raw);
                return true;
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
                return false;
            }
        }

        /// <summary>
        /// True when the text holds more U+FFFD than the file's bytes encode: characters were not UTF-8 and would be lost on a write.
        /// False when the bytes could not be read (then the copy would be the text, which has lost them already).
        /// </summary>
        private bool LostCharacters(string text)
        {
            if (_raw == null)
                return false;
            int inText = 0, inBytes = 0;
            for (int i = 0; i < text.Length; i++)
                if (text[i] == (char)0xFFFD)
                    inText++;
            if (inText == 0)
                return false;
            for (int i = 0; i + 2 < _raw.Length; i++)
            {
                if (_raw[i] == 0xEF && _raw[i + 1] == 0xBF && _raw[i + 2] == 0xBD)
                {
                    inBytes++;
                    i += 2;
                }
            }
            return inText > inBytes;
        }

        /// <summary>
        /// Writes the settings at load. A failed write (the file is emptied when it is opened) puts the file's own bytes or text back.
        /// </summary>
        private void SaveAtLoad(string text, string data)
        {
            if (WriteQuiet(CONFIG_FILE, data))
                return;
            var restored = false;
            if (_raw != null)
            {
                try
                {
                    using (var writer = MyAPIGateway.Utilities.WriteBinaryFileInWorldStorage(CONFIG_FILE, typeof(Settings)))
                        writer.Write(_raw);
                    restored = true;
                }
                catch (Exception ex)
                {
                    _session.Logs.LogException(ex);
                }
            }
            if (!restored)
                restored = WriteQuiet(CONFIG_FILE, text);
            _session.Logs.WriteLine(restored ? $"{CONFIG_FILE} could not be written: it was put back as it was" : $"{CONFIG_FILE} could not be written or put back: check the file");
        }

        /// <summary>ToolCore.cfg's bytes, or null when they could not be read.</summary>
        private byte[] ReadRaw()
        {
            try
            {
                using (var reader = MyAPIGateway.Utilities.ReadBinaryFileInWorldStorage(CONFIG_FILE, typeof(Settings)))
                    return reader.ReadBytes((int)reader.BaseStream.Length);
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
                return null;
            }
        }

        /// <summary>False, with the error logged, when the file could not be written.</summary>
        private bool WriteQuiet(string name, string data)
        {
            try
            {
                using (var writer = MyAPIGateway.Utilities.WriteFileInWorldStorage(name, typeof(Settings)))
                    writer.Write(data);
                return true;
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
                return false;
            }
        }

        /// <summary>After a failed save: the settings in effect go back into ToolCore.cfg.</summary>
        private void RestoreQuiet()
        {
            try
            {
                WriteQuiet(CONFIG_FILE, MyAPIGateway.Utilities.SerializeToXML(CoreSettings));
            }
            catch (Exception ex)
            {
                _session.Logs.LogException(ex);
            }
        }


    }

}
