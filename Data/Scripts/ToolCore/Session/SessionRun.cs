using Sandbox.Game;
using Sandbox.Game.Entities;
using Sandbox.ModAPI;
using System;
using ToolCore.Utils;
using VRage.Game.Components;
using VRage.Utils;

namespace ToolCore.Session
{
    [MySessionComponentDescriptor(MyUpdateOrder.BeforeSimulation | MyUpdateOrder.AfterSimulation)]
    internal partial class ToolSession : MySessionComponentBase
    {
        internal int Tick;
        internal int TickMod10;
        internal int TickMod20;
        internal int TickMod60;
        internal int TickMod120;
        internal bool Tick10;
        internal bool Tick20;
        internal bool Tick60;
        internal bool Tick120;
        internal bool Tick600;

        internal bool IsServer;
        internal bool IsDedicated;
        internal bool IsMultiPlayer;

        private bool FirstRun = true;

        public override void LoadData()
        {
            IsServer = MyAPIGateway.Session.IsServer;
            IsMultiPlayer = MyAPIGateway.Multiplayer.MultiplayerActive;
            IsDedicated = MyAPIGateway.Utilities.IsDedicated;

            MyEntities.OnEntityCreate += OnEntityCreate;
            MyEntities.OnCloseAll += OnCloseAll;

            Logs.Init();

            LoadDefinitions();
            LoadToolCoreDefs();

            if (!IsDedicated)
            {
                MyAPIGateway.TerminalControls.CustomActionGetter += Controls.CustomActionGetter;
                MyAPIGateway.TerminalControls.CustomControlGetter += Controls.CustomControlGetter;
            }
        }

        public override void BeforeStart()
        {
            if (IsMultiPlayer)
            {
                if (IsServer)
                {
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Networking.ServerPacketId, Networking.ProcessPacket);

                    MyVisualScriptLogicProvider.PlayerDisconnected += PlayerDisconnected;
                    MyVisualScriptLogicProvider.PlayerRespawnRequest += PlayerConnected;
                }
                else
                {
                    MyAPIGateway.Multiplayer.RegisterSecureMessageHandler(Networking.ClientPacketId, Networking.ProcessPacket);

                    // The server sends its config on respawn too; asking here covers players who join already spawned
                    Networking.RequestServerConfig();
                }
            }
            RefreshNpcIds();

            APIServer.Load();
            DSAPI.Load();

            if (IsServer)
            {
                Settings.LoadConfigFile();
                LoadSettings(Settings.CoreSettings);
                UpdateRates(true);
            }

            if (!IsDedicated)
                Admin = new Admin.AdminPanel(this);
            //Controls.CreateTerminalControls<IMyConveyorSorter>();

        }

        public override void UpdateBeforeSimulation()
        {
            Tick++;
            TickMod10 = Tick % 10;
            TickMod20 = Tick % 20;
            TickMod60 = Tick % 60;
            TickMod120 = Tick % 120;

            Tick10 = Tick % 10 == 0;
            Tick20 = TickMod20 == 0;
            Tick60 = TickMod60 == 0;
            Tick120 = Tick % 120 == 0;
            Tick600 = Tick % 600 == 0;

            CompLoop();

            // Changes a client sent past its packet limit: it gets the tools' real state back
            if (IsServer && IsMultiPlayer && Tick60)
            {
                try { Networking.SendResyncs(); }
                catch (Exception ex) { Logs.LogException(ex); }
            }

            if (!_startComps.IsEmpty || !_startGrids.IsEmpty)
                StartComps();

            // Programmable blocks with tool events are run with them, once per tick
            if (IsServer)
            {
                try { API.FlushPbEvents(); }
                catch (Exception ex) { Logs.LogException(ex); }
            }

            if (FirstRun)
            {
                if (!IsDedicated)
                    InitPlayers();
                FirstRun = false;
            }

            // An error in one of these must not stop the session's update: it is logged, and the next tick tries again
            if (Tick600)
            {
                try { RefreshNpcIds(); }
                catch (Exception ex) { Logs.LogException(ex); }
            }

            if (Tick60)
            {
                if (IsServer)
                {
                    try { UpdateRates(); }
                    catch (Exception ex) { Logs.LogException(ex); }
                }
                try { Skins.Tick60(); }
                catch (Exception ex) { Logs.LogException(ex); }
                Logs.Flush();
            }

            try { Admin?.Tick(); }
            catch (Exception ex) { Logs.LogException(ex); }
        }

        public override void UpdateAfterSimulation()
        {
            if (IsDedicated) return;
            try
            {
                AvLoop();
            }
            catch (Exception ex)
            {
                Logs.LogException(ex);
            }
        }

        private void RefreshNpcIds()
        {
            var ids = new System.Collections.Generic.HashSet<long>();
            foreach (var faction in MyAPIGateway.Session.Factions.Factions)
            {
                if (!faction.Value.AcceptHumans || faction.Value.IsEveryoneNpc())
                {
                    foreach (var mbr in faction.Value.Members.Values)
                        ids.Add(mbr.PlayerId);
                }
            }
            NpcIds = ids;
        }

        protected override void UnloadData()
        {
            if (IsMultiPlayer)
            {
                if (IsServer)
                {
                    MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Networking.ServerPacketId, Networking.ProcessPacket);

                    MyVisualScriptLogicProvider.PlayerDisconnected -= PlayerDisconnected;
                    MyVisualScriptLogicProvider.PlayerRespawnRequest -= PlayerConnected;
                }
                else
                {
                    MyAPIGateway.Multiplayer.UnregisterSecureMessageHandler(Networking.ClientPacketId, Networking.ProcessPacket);
                }
            }

            MyEntities.OnEntityCreate -= OnEntityCreate;
            MyEntities.OnCloseAll -= OnCloseAll;

            if (!IsDedicated)
            {
                MyAPIGateway.TerminalControls.CustomActionGetter -= Controls.CustomActionGetter;
                MyAPIGateway.TerminalControls.CustomControlGetter -= Controls.CustomControlGetter;
            }

            Logs.WriteLine($"Waiting for tasks to complete before closing...");
            var taskCount = 0;
            for (int i = 0; i < ToolList.Count; i++)
            {
                var comp = ToolList[i];
                if (!comp.GridsTask.IsComplete)
                {
                    comp.GridsTask.Wait();
                    taskCount++;
                }
            }
            for (int i = 0; i < ClosingTasks.Count; i++)
            {
                if (!ClosingTasks[i].IsComplete)
                {
                    ClosingTasks[i].Wait();
                    taskCount++;
                }
            }
            // Drill jobs write voxels: they finish before the session goes
            for (int i = 0; i < RunningDrills.Count; i++)
            {
                if (!RunningDrills[i].Job.IsComplete)
                {
                    RunningDrills[i].Job.Wait();
                    taskCount++;
                }
            }
            Logs.WriteLine($"Waited for {taskCount} tasks to complete before closing");

            try
            {
                // Each step on its own: one that fails must not leave the others undone (the API message handler stays registered otherwise)
                try { Admin?.Unload(); } catch (Exception ex) { Logs.LogException(ex); }
                Admin = null;
                try { DSAPI.Unload(); } catch (Exception ex) { Logs.LogException(ex); }
                try { APIServer.Unload(); } catch (Exception ex) { Logs.LogException(ex); }
                try { API.Unload(); } catch (Exception ex) { Logs.LogException(ex); }
                try { Controls.Clean(); } catch (Exception ex) { Logs.LogException(ex); }
                try { Settings.Clean(); } catch (Exception ex) { Logs.LogException(ex); }
            }
            finally
            {
                // The log is closed, and the session's lists cleared, whatever failed above
                Logs.Close();
                Clean();
            }

        }

    }
}
