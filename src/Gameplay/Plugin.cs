using System;
using BepInEx;
using HarmonyLib;
using UnityEngine;
using DarkwoodMultiplayerFramework.DarkwoodAdapter;

[assembly:System.Reflection.AssemblyVersion("2.3.15.0")]
[assembly:System.Reflection.AssemblyProduct("Darkwood Together")]

namespace DarkwoodMultiplayerFramework.Core
{
    internal static class BuildIdentity
    {
        public const string Version = "2.3.15";
        public const string GitCommit = "";
        public const string SourceFingerprint = "darkwood-together-" + Version;
        // Deterministic Roslyn builds assign the same module ID only to identical inputs.
        public static readonly string SourceHash = typeof(BuildIdentity).Module.ModuleVersionId.ToString("N");
        public const bool GitDirty = false;
    }
}

namespace DarkwoodTogether
{
    [BepInPlugin(Id, "Darkwood Together", DisplayVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string Id = "local.darkwood.together";
        public const string DisplayVersion = DarkwoodMultiplayerFramework.Core.BuildIdentity.Version;
        private GameObject? session;
        private bool active;

        private void Awake()
        {
            Fix.Log = Logger;
            try
            {
                var harmony = Fix.Patcher;
                foreach (var type in typeof(Plugin).Assembly.GetTypes())
                {
                    if (type.IsDefined(typeof(HarmonyPatch), false))
                        harmony.CreateClassProcessor(type).Patch();
                }
                ControlGuide.Init(Config);
                Fix.InstallMorningClock(Config);
                Fix.InstallDifficulty(Config);
                Fix.Install();
                CoopRooms.Init();
                session = new GameObject("Darkwood Together");
                DontDestroyOnLoad(session);
                var runtime = session.AddComponent<DarkwoodAdapterRuntime>();
                runtime.Initialize(Logger);
                runtime.Configure(Config);

                session.AddComponent<CoopMenu>();
                active = true;
                Logger.LogInfo($"Darkwood Together {DisplayVersion} started. Game content: {GameContent.Version}.");
            }
            catch (Exception error)
            {
                if (session) Destroy(session);
                Fix.Patcher.UnpatchSelf();
                Logger.LogError("Could not initialize multiplayer. " + error);
            }
        }

        private bool Running => active && DarkwoodAdapterRuntime.Instance && !DarkwoodAdapterRuntime.Instance!.IsQuitting;
        private void Update()
        {
            if (!Running) return;
            try { CoopRooms.Tick(); Fix.Frame(); }
            catch (Exception e) { Fix.Warning("Frame", e); }
        }
        private void FixedUpdate()
        {
            if (!Running) return;
            try { Fix.MoveLeaves(); }
            catch (Exception e) { Fix.Warning("Moving doors", e); }
            Fix.BeginPlayerStep();
            try { Fix.EnemyStep(); }
            catch (Exception e) { Fix.Warning("Enemy contact", e); }
        }
        private void LateUpdate()
        {
            if(!Running)return;
            try { Fix.FinishNetworkFrame(); }
            catch(Exception e) { Fix.Warning("Sending the current game frame",e); }
            Fix.Draw();
        }
        private void OnGUI() { if(active && Event.current.type==EventType.Repaint) Fix.DrawTracker(); }
        private void OnApplicationQuit() { if (active) { Fix.BeginShutdown(); Fix.AudioQuit(); Fix.StoreOnQuit(); CoopRooms.Shutdown(); CoopSaves.Release(); } }
        private void OnDestroy() { if (active) { Fix.AudioQuit(); Fix.ClearDisplay(); } }
    }
}
