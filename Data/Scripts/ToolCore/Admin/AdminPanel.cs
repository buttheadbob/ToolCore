using System;
using System.Collections.Generic;
using RichHudFramework.Client;
using RichHudFramework.UI.Client;
using Sandbox.ModAPI;
using ToolCore.Definitions;
using ToolCore.Session;
using VRage.Utils;

namespace ToolCore.Admin
{
    /// <summary>
    /// The admin panel, opened and closed with "/toolcore" by Admins and Owners. Players get nothing: for them the command is left alone.
    /// The server checks the sender's promote level again on every request. Rich HUD runs on clients only; a dedicated server has no panel.
    /// Holds the server's settings as last received and the admin's draft of them. Owned by the session and dropped in its UnloadData.
    /// </summary>
    internal sealed class AdminPanel
    {
        internal const string Command = "/toolcore";
        internal const string ChatName = "ToolCore";

        internal readonly ToolSession Session;
        private AdminView _view;
        private bool _loaded, _ready, _hooked;

        /// <summary>The settings as the server has them, and the admin's edits.</summary>
        internal ToolCoreSettings Server;
        internal ToolCoreSettings Draft;
        internal AdminStatus Status;

        /// <summary>The last answer from the server, for the footer.</summary>
        internal string Reply;
        internal bool ReplyOk;
        internal bool Waiting;
        internal int Version;

        /// <summary>The server's settings revision the draft is based on. The server refuses a save made from an older one.</summary>
        internal int ServerRevision;
        private DateTime _waitingSince;
        private const double WaitSeconds = 10;

        private long _serverTicks;
        private DateTime _receivedLocal;

        internal AdminPanel(ToolSession session)
        {
            Session = session;
            MyAPIGateway.Utilities.MessageEnteredSender += OnMessage;
            _hooked = true;
            _loaded = true;
            RichHudClient.Init("ToolCore", OnReady, OnReset);
        }

        internal void Unload()
        {
            if (_hooked)
                MyAPIGateway.Utilities.MessageEnteredSender -= OnMessage;
            _hooked = false;
            _view?.Close();
            _view = null;
            _ready = false;
            _loaded = false;
        }

        private void OnReady()
        {
            HudMain.Init();
            // After a Rich HUD reset the framework may still hold the cursor request of a panel that was open
            if (!IsOpen)
                HudMain.EnableCursor = false;
            _ready = true;
        }

        private void OnReset()
        {
            // Rich HUD Master went away or reloaded: its elements are gone, and so are the key blacklist and the cursor
            _view?.GiveBackGameHud();
            try { HudMain.EnableCursor = false; }
            catch (Exception e) { MyLog.Default.WriteLineAndConsole("[ToolCore] admin panel reset: " + e.Message); }
            _ready = false;
            _view = null;
        }

        internal bool IsOpen { get { return _view != null && _view.IsOpen; } }

        internal static bool LocalIsAdmin()
        {
            return MyAPIGateway.Session != null && ToolSession.IsAdmin(MyAPIGateway.Multiplayer.MyId);
        }

        private void OnMessage(ulong sender, string text, ref bool sendToOthers)
        {
            if (text == null || !text.Trim().Equals(Command, StringComparison.OrdinalIgnoreCase))
                return;
            if (!LocalIsAdmin())
                return;
            sendToOthers = false;
            // The game calls chat handlers without a catch: an error here (Rich HUD unloaded after its own errors) is logged
            try
            {
                if (!Toggle())
                    MyAPIGateway.Utilities.ShowMessage(ChatName, "The admin panel needs the Rich HUD Master mod (Workshop 1965654081). If it is in this world, it is still starting: try again in a few seconds.");
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ToolCore] admin panel could not open: " + e);
                MyAPIGateway.Utilities.ShowMessage(ChatName, "The admin panel could not open: Rich HUD is not running in this session.");
            }
        }

        /// <summary>Opens or closes the panel. False when Rich HUD is not running.</summary>
        internal bool Toggle()
        {
            if (!_loaded)
                return false;
            if (!_ready || !RichHudClient.Registered)
            {
                // After Rich HUD Master reloads, this client must register again
                if (_ready)
                    OnReset();
                RichHudClient.Init("ToolCore", OnReady, OnReset);
                if (!_ready || !RichHudClient.Registered)
                    return false; // still registering: the next command opens it
            }
            if (_view == null)
            {
                try
                {
                    _view = new AdminView(this);
                }
                catch (Exception e)
                {
                    MyLog.Default.WriteLineAndConsole("[ToolCore] admin panel could not be built: " + e);
                    _view = null;
                    return false;
                }
            }
            if (_view.IsOpen)
                _view.Close();
            else
            {
                if (!Waiting)
                    Reply = null; // a reply from an earlier visit is not news
                _view.Open();
                Request(AdminKind.Get);
            }
            return true;
        }

        internal void Tick()
        {
            if (_view == null || !_view.IsOpen)
                return;
            if (!LocalIsAdmin() || !RichHudClient.Registered)
            {
                _view.Close();
                if (!RichHudClient.Registered)
                    OnReset();
                return;
            }
            if (Waiting && (DateTime.UtcNow - _waitingSince).TotalSeconds > WaitSeconds)
            {
                Waiting = false;
                if (Server == null)
                    Request(AdminKind.Get); // no settings yet: ask again
                else
                {
                    Reply = "No answer from the server. Try again.";
                    ReplyOk = false;
                }
                Version++;
            }
            try
            {
                _view.Tick();
            }
            catch (Exception e)
            {
                MyLog.Default.WriteLineAndConsole("[ToolCore] admin panel error, closing it: " + e);
                _view.Close();
            }
        }

        internal void Request(AdminKind kind, ToolCoreSettings settings = null)
        {
            if (kind != AdminKind.Status)
            {
                Waiting = true;
                _waitingSince = DateTime.UtcNow;
                Version++; // the buttons follow Waiting
            }
            Session.RequestAdmin(new AdminPacket { Kind = (byte)kind, Settings = settings, Revision = ServerRevision, RequestId = kind == AdminKind.Submit ? _submitId : 0 });
        }

        internal void Apply()
        {
            if (Draft == null || Waiting)
                return;
            Reply = null;
            // What was sent: edits made while the save is on its way are kept on top of the saved values
            var submitted = Copy(Draft);
            Normalise(submitted);
            _submitId++;
            _submitted[_submitId] = submitted;
            _submittedEvents[_submitId] = (RateEvent[])Draft.Events.Clone();
            Request(AdminKind.Submit, Copy(Draft));
        }

        /// <summary>What each save sent, by its number, until its answer arrives (a late answer after a timeout finds its own).</summary>
        private readonly Dictionary<int, ToolCoreSettings> _submitted = new Dictionary<int, ToolCoreSettings>();
        /// <summary>The draft's own event objects at each save, in the order sent (the saved copy's events follow it)</summary>
        private readonly Dictionary<int, RateEvent[]> _submittedEvents = new Dictionary<int, RateEvent[]>();
        /// <summary>Which of the server's events each draft event came from, by its place in Server.Events; none for new ones</summary>
        private readonly Dictionary<RateEvent, int> _eventOrigin = new Dictionary<RateEvent, int>();

        /// <summary>The server's event this draft event came from, or null for an event the server does not have</summary>
        internal RateEvent ServerEventFor(RateEvent draftEvent)
        {
            var events = Server?.Events;
            int index;
            return draftEvent != null && events != null && _eventOrigin.TryGetValue(draftEvent, out index) && index >= 0 && index < events.Length ? events[index] : null;
        }

        /// <summary>Each draft event came from the server's event at the same place (the draft was just copied from it)</summary>
        private void OriginFromServer()
        {
            _eventOrigin.Clear();
            var events = Draft?.Events;
            if (events == null)
                return;
            for (int i = 0; i < events.Length; i++)
                _eventOrigin[events[i]] = i;
        }
        private int _submitId;

        internal void Revert()
        {
            if (Server == null || Waiting)
                return;
            Draft = Copy(Server);
            OriginFromServer();
            // A save still unanswered (the wait timed out) no longer has the draft's edits: its late answer is any other save
            _submitted.Clear();
            _submittedEvents.Clear();
            Reply = null;
            Version++;
        }

        internal void OnPacket(AdminPacket packet)
        {
            if (packet == null)
                return;
            if (packet.ServerTicks > 0)
            {
                _serverTicks = packet.ServerTicks;
                _receivedLocal = DateTime.UtcNow;
            }
            switch ((AdminKind)packet.Kind)
            {
                case AdminKind.Data:
                    if (packet.Settings == null)
                        return;
                    var oldServer = Server;
                    var oldDraft = Draft;
                    Server = packet.Settings;
                    Normalise(Server);
                    ServerRevision = packet.Revision;
                    // A save or a first load: the draft follows the server. Otherwise the admin's edits are kept on top of
                    // the server's new copy, so another admin's saved changes are not undone.
                    var eventsLost = false;
                    var draftEventsKept = false;
                    // The answer to the latest save: what was sent is now saved, later edits stay on top. Any other copy
                    // (a load, another admin's save, a late answer to an older save) keeps all the admin's edits on top.
                    var latest = packet.RequestId != 0 && packet.RequestId == _submitId;
                    ToolCoreSettings sent = null;
                    var answered = packet.RequestId != 0 && _submitted.TryGetValue(packet.RequestId, out sent);
                    var saved = answered && packet.Text != null && packet.Ok;
                    if (oldDraft == null || oldServer == null)
                        Draft = Copy(Server);
                    else if (saved)
                        Draft = Rebase(oldDraft, sent, Server, out eventsLost, out draftEventsKept);
                    else
                        Draft = Rebase(oldDraft, oldServer, Server, out eventsLost, out draftEventsKept);
                    if (!draftEventsKept)
                        OriginFromServer();
                    else
                    {
                        // The draft's events stay, copied in order, on a server copy whose events are those they were edited from:
                        // the copy sent by this save (a place in it is a place in the draft as sent), or the previous copy
                        RateEvent[] sentEvents = null;
                        if (saved)
                            _submittedEvents.TryGetValue(packet.RequestId, out sentEvents);
                        var origins = new int[oldDraft.Events.Length];
                        for (int i = 0; i < origins.Length; i++)
                        {
                            int o;
                            if (saved)
                                o = sentEvents != null ? Array.IndexOf(sentEvents, oldDraft.Events[i]) : -1;
                            else if (!_eventOrigin.TryGetValue(oldDraft.Events[i], out o))
                                o = -1;
                            origins[i] = o;
                        }
                        _eventOrigin.Clear();
                        for (int i = 0; i < origins.Length && i < Draft.Events.Length; i++)
                            _eventOrigin[Draft.Events[i]] = origins[i];
                    }
                    if (answered)
                    {
                        _submitted.Remove(packet.RequestId);
                        _submittedEvents.Remove(packet.RequestId);
                    }
                    if (latest)
                    {
                        _submitted.Clear();
                        _submittedEvents.Clear();
                    }
                    if (packet.RequestId == 0 || latest)
                        Waiting = false;
                    // A refused answer (a stale save) that leaves no edits in the draft: everything is saved already (an earlier save
                    // of the same edits, or REVERT), so its text would say edits were kept
                    if (packet.Text != null && !(latest && !packet.Ok && Changes() == 0))
                    {
                        Reply = packet.Text;
                        ReplyOk = packet.Ok;
                    }
                    else if (latest && Changes() == 0)
                        Reply = null; // nothing left unsaved: an earlier "no answer" no longer holds
                    if (eventsLost)
                    {
                        Reply = "Another admin changed the events first. Your event edits were not kept; your other edits were.";
                        ReplyOk = false;
                    }
                    Version++;
                    break;
                case AdminKind.Reply:
                    if (packet.RequestId != 0)
                    {
                        // answered: its copy is not needed
                        _submitted.Remove(packet.RequestId);
                        _submittedEvents.Remove(packet.RequestId);
                    }
                    if (packet.RequestId != 0 && packet.RequestId != _submitId)
                        break; // a late answer to an older save
                    _submitted.Clear();
                    _submittedEvents.Clear();
                    Waiting = false;
                    Reply = packet.Text;
                    ReplyOk = packet.Ok;
                    Version++;
                    break;
                case AdminKind.Status:
                    Status = packet.Status;
                    break;
            }
        }

        /// <summary>The server's clock now, worked out from its last packet.</summary>
        internal DateTime ServerNow
        {
            get
            {
                if (_serverTicks <= 0)
                    return DateTime.UtcNow;
                return new DateTime(_serverTicks, DateTimeKind.Utc) + (DateTime.UtcNow - _receivedLocal);
            }
        }

        /// <summary>The number of values in the draft that differ from the server's.</summary>
        internal int Changes()
        {
            if (Draft == null || Server == null)
                return 0;
            int n = 0;
            for (int i = 0; i < RateValues.Count; i++)
            {
                if (Draft.Rates.Get(i) != Server.Rates.Get(i))
                    n++;
            }
            // Each draft event against the server's event it came from; a server event no draft event came from was deleted
            var fromServer = 0;
            for (int i = 0; i < Draft.Events.Length; i++)
            {
                var s = ServerEventFor(Draft.Events[i]);
                if (s != null)
                    fromServer++;
                if (s == null || !SameEvent(Draft.Events[i], s))
                    n++;
            }
            n += Server.Events.Length - fromServer;
            for (int i = 0; i < Draft.Materials.Length && i < Server.Materials.Length; i++)
            {
                if (Draft.Materials[i].Hardness != Server.Materials[i].Hardness)
                    n++;
            }
            return n;
        }

        /// <summary>The server's new settings with the admin's edits (what differed between their draft and the old server copy) on top.</summary>
        private static ToolCoreSettings Rebase(ToolCoreSettings draft, ToolCoreSettings oldServer, ToolCoreSettings newServer, out bool eventsLost, out bool draftEventsKept)
        {
            var result = Copy(newServer);
            eventsLost = false;
            draftEventsKept = false;
            for (int i = 0; i < RateValues.Count; i++)
            {
                if (draft.Rates.Get(i) != oldServer.Rates.Get(i))
                    result.Rates.Set(i, draft.Rates.Get(i));
            }
            // Events have no ids to merge by: the admin's event edits are kept only when no one else changed the events
            if (!SameEvents(draft.Events, oldServer.Events) && !SameEvents(newServer.Events, oldServer.Events))
                eventsLost = true;
            else if (!SameEvents(draft.Events, oldServer.Events))
            {
                var events = new RateEvent[draft.Events.Length];
                for (int i = 0; i < events.Length; i++)
                    events[i] = draft.Events[i].Copy();
                result.Events = events;
                draftEventsKept = true;
            }
            for (int i = 0; i < draft.Materials.Length; i++)
            {
                var d = draft.Materials[i];
                for (int j = 0; j < oldServer.Materials.Length; j++)
                {
                    if (oldServer.Materials[j].Category != d.Category || oldServer.Materials[j].Hardness == d.Hardness)
                        continue;
                    for (int k = 0; k < result.Materials.Length; k++)
                    {
                        if (result.Materials[k].Category == d.Category)
                            result.Materials[k].Hardness = d.Hardness;
                    }
                }
            }
            return result;
        }

        private static bool SameEvents(RateEvent[] a, RateEvent[] b)
        {
            if (a.Length != b.Length)
                return false;
            for (int i = 0; i < a.Length; i++)
            {
                if (!SameEvent(a[i], b[i]))
                    return false;
            }
            return true;
        }

        internal static bool SameEvent(RateEvent a, RateEvent b)
        {
            // Only a once-event has a date and only a weekly one a weekday (the server clears them on the others)
            return a.Name == b.Name && a.Enabled == b.Enabled && a.Repeat == b.Repeat && (a.Repeat != EventRepeat.Weekly || a.Weekday == b.Weekday)
                && (a.Repeat != EventRepeat.Once || (a.Date ?? "") == (b.Date ?? ""))
                && a.StartMinute == b.StartMinute && a.DurationMinutes == b.DurationMinutes && a.Rates.SameAs(b.Rates);
        }

        private static void Normalise(ToolCoreSettings s)
        {
            if (s.Rates == null)
                s.Rates = new RateValues();
            if (s.Events == null)
                s.Events = new RateEvent[0];
            if (s.Materials == null)
                s.Materials = new ToolCoreSettings.MaterialData[0];
            for (int i = 0; i < s.Events.Length; i++)
            {
                if (s.Events[i] == null)
                    s.Events[i] = new RateEvent();
                if (s.Events[i].Rates == null)
                    s.Events[i].Rates = new RateValues();
            }
        }

        internal static ToolCoreSettings Copy(ToolCoreSettings s)
        {
            var events = new RateEvent[s.Events?.Length ?? 0];
            for (int i = 0; i < events.Length; i++)
                events[i] = s.Events[i].Copy();
            var materials = new ToolCoreSettings.MaterialData[s.Materials?.Length ?? 0];
            for (int i = 0; i < materials.Length; i++)
                materials[i] = new ToolCoreSettings.MaterialData { Category = s.Materials[i].Category, Hardness = s.Materials[i].Hardness };
            return new ToolCoreSettings
            {
                Version = s.Version,
                RespectPlayerMaxPCU = s.RespectPlayerMaxPCU,
                Rates = (s.Rates ?? new RateValues()).Copy(),
                Events = events,
                Materials = materials,
            };
        }
    }
}
