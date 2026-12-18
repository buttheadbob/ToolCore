using Sandbox.ModAPI;
using System;
using System.Collections.Generic;
using ToolCore.Comp;
using ToolCore.Definitions;
using VRage.Game.ModAPI;
using static ToolCore.Comp.ToolComp;

namespace ToolCore.Session
{
    /// <summary>
    /// Admin rates and events: the server works out the rates in effect once a second and answers the admin panel.
    /// </summary>
    internal partial class ToolSession
    {
        /// <summary>
        /// Server: the rates in effect now, from the base rates and the events running. Clients get them when they change.
        /// </summary>
        internal void UpdateRates(bool forceSend = false)
        {
            if (!IsServer || Settings.CoreSettings == null)
                return;

            var now = DateTime.UtcNow;
            var combined = RateSchedule.Combine(Settings.CoreSettings.Rates, Settings.CoreSettings.Events, now, _activeEvents);

            // Log events that started or ended
            // By value: an admin save replaces the event objects, and a running event that did not change is not news
            for (int i = 0; i < _activeEvents.Count; i++)
            {
                if (!HasEvent(Rates.Active, _activeEvents[i]))
                    Logs.WriteLine($"Event started: {Utils.Logs.Clean(_activeEvents[i].Name)}");
            }
            for (int i = 0; i < Rates.Active.Count; i++)
            {
                if (!HasEvent(_activeEvents, Rates.Active[i]))
                    Logs.WriteLine($"Event ended: {Utils.Logs.Clean(Rates.Active[i].Name)}");
            }
            Rates.Active.Clear();
            Rates.Active.AddRange(_activeEvents);

            if (Rates.Set(combined) || forceSend)
            {
                Logs.WriteLine($"Rates now: drill amount {Rates.Effective.DrillAmount:0.###} yield {Rates.Effective.DrillYield:0.###} interval {Rates.Effective.DrillInterval:0.###}; weld amount {Rates.Effective.WeldAmount:0.###} interval {Rates.Effective.WeldInterval:0.###}; grind amount {Rates.Effective.GrindAmount:0.###} interval {Rates.Effective.GrindInterval:0.###}");
                if (IsMultiPlayer)
                    Networking.BroadcastSettings();
            }
        }

        private static bool HasEvent(List<RateEvent> list, RateEvent e)
        {
            for (int i = 0; i < list.Count; i++)
            {
                if (ToolCore.Admin.AdminPanel.SameEvent(list[i], e))
                    return true;
            }
            return false;
        }

        internal static bool IsAdmin(ulong steamId)
        {
            return steamId != 0 && MyAPIGateway.Session.GetUserPromoteLevel(steamId) >= MyPromoteLevel.Admin;
        }

        /// <summary>
        /// Server: a request from an admin's panel. Anyone below Admin gets no answer.
        /// </summary>
        internal void HandleAdmin(AdminPacket packet, ulong sender)
        {
            if (packet == null)
                return;
            if (!IsAdmin(sender))
            {
                Networking.LogRefused(sender, "admin request from a player who is not an admin");
                return;
            }

            switch ((AdminKind)packet.Kind)
            {
                case AdminKind.Get:
                    SendAdmin(sender, AdminData(null, true));
                    break;
                case AdminKind.Submit:
                    if (packet.Revision != AdminRevision)
                    {
                        // Made from an older copy: saving it would undo what another admin saved since (or this admin's own
                        // earlier save, answered after the panel stopped waiting)
                        var own = sender == AdminLastSaver && packet.Revision == AdminRevision - 1;
                        var stale = AdminData(own ? "Your earlier save was applied first. Your edits are kept: check them and press APPLY." : "Another admin saved first. Your edits are kept: check them and press APPLY.", false);
                        stale.RequestId = packet.RequestId;
                        SendAdmin(sender, stale);
                        break;
                    }
                    string error;
                    if (!Settings.TryApplyAdmin(packet.Settings, out error))
                    {
                        SendAdmin(sender, new AdminPacket { PacketType = (byte)PacketType.Admin, Kind = (byte)AdminKind.Reply, Ok = false, Text = error, ServerTicks = DateTime.UtcNow.Ticks, RequestId = packet.RequestId });
                        break;
                    }
                    AdminRevision++;
                    AdminLastSaver = sender;
                    Logs.WriteLine($"Settings changed by admin {AdminName(sender)}");
                    LoadSettings(Settings.CoreSettings);
                    Networking.ClearSettingsCache();
                    UpdateRates(true);
                    var saved = AdminData("Saved.", true);
                    saved.RequestId = packet.RequestId;
                    SendAdmin(sender, saved);
                    break;
                case AdminKind.Status:
                    // No settings copy: the status is asked for every 2 s while the status page is shown
                    SendAdmin(sender, new AdminPacket
                    {
                        PacketType = (byte)PacketType.Admin,
                        Kind = (byte)AdminKind.Status,
                        Ok = true,
                        ServerTicks = DateTime.UtcNow.Ticks,
                        Revision = AdminRevision,
                        Status = BuildStatus(),
                    });
                    break;
            }
        }

        private string AdminName(ulong steamId)
        {
            var identityId = MyAPIGateway.Players.TryGetIdentityId(steamId);
            return identityId != 0 ? identityId.ToString() : steamId.ToString();
        }

        private AdminPacket AdminData(string text, bool ok)
        {
            return new AdminPacket
            {
                PacketType = (byte)PacketType.Admin,
                Kind = (byte)AdminKind.Data,
                Settings = Settings.AdminView(),
                Ok = ok,
                Text = text,
                ServerTicks = DateTime.UtcNow.Ticks,
                Status = null,
                Revision = AdminRevision,
            };
        }

        private AdminStatus BuildStatus()
        {
            var status = new AdminStatus
            {
                Loaded = new int[3],
                Working = new int[3],
                DrillJobsRunning = RunningDrills.Count,
                DrillJobsWaiting = WaitingDrills.Count,
                Effective = Rates.Effective.Copy(),
                ActiveEvents = new string[Rates.Active.Count],
                ActiveEnds = new long[Rates.Active.Count],
            };
            for (int i = 0; i < ToolList.Count; i++)
            {
                var comp = ToolList[i];
                if (comp.Closed)
                    continue;
                var kind = comp.Mode == ToolMode.Drill ? 0 : comp.Mode == ToolMode.Weld ? 1 : 2;
                status.Loaded[kind]++;
                // A drill's flag is set only while its job runs: one that worked in the last second counts too
                if (comp.Working || Tick - comp.LastWorkTick <= 60)
                    status.Working[kind]++;
            }
            var now = DateTime.UtcNow;
            for (int i = 0; i < Rates.Active.Count; i++)
            {
                DateTime ends;
                RateSchedule.IsActive(Rates.Active[i], now, out ends);
                status.ActiveEvents[i] = Rates.Active[i].Name;
                status.ActiveEnds[i] = ends.Ticks;
            }
            return status;
        }

        /// <summary>
        /// Server: answers an admin. The host's own panel is answered directly.
        /// </summary>
        private void SendAdmin(ulong steamId, AdminPacket packet)
        {
            if (!IsDedicated && steamId == MyAPIGateway.Multiplayer.MyId)
            {
                Admin?.OnPacket(packet);
                return;
            }
            Networking.SendPacketToClient(packet, steamId);
        }

        /// <summary>
        /// Admin panel: sends a request to the server. On the server (single player or host) it is handled at once.
        /// </summary>
        internal void RequestAdmin(AdminPacket packet)
        {
            packet.PacketType = (byte)PacketType.Admin;
            if (IsServer)
            {
                // Called from the panel's button: an error must not reach the UI (the panel then reports no answer)
                try { HandleAdmin(packet, MyAPIGateway.Multiplayer.MyId); }
                catch (Exception ex) { Logs.LogException(ex); }
            }
            else
                Networking.SendPacketToServer(packet);
        }
    }
}
