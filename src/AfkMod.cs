using System;
using System.Collections.Generic;
using System.Reflection;
using Vintagestory.API.Common;
using Vintagestory.API.Common.Entities;
using Vintagestory.API.Config;
using Vintagestory.API.Server;

namespace AfkMod
{
    public class AfkConfig
    {
        public int WartezeitSekunden = 5;    // so lange stillstehen, bis AFK aktiv wird
        public int KampfSperreSekunden = 15; // kein /afk kurz nach erlittenem Schaden
        public int AbklingzeitSekunden = 30; // Pause nach dem Ende von AFK
    }

    public class AfkModSystem : ModSystem
    {
        const string HarmonyId = "afkmod";

        // Spieler-UIDs
        static readonly HashSet<string> Afk = new HashSet<string>();
        static readonly Dictionary<string, long> Pending = new Dictionary<string, long>();
        static readonly Dictionary<string, long> LastDamage = new Dictionary<string, long>();
        static readonly Dictionary<string, long> LastEnd = new Dictionary<string, long>();

        ICoreServerAPI sapi;
        AfkConfig config;
        // Harmony wird per Reflection geladen: Quellcode-Mods dürfen nicht direkt darauf verweisen
        object harmony;
        Type harmonyType, harmonyMethodType;
        const BindingFlags All = BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic;

        public override bool ShouldLoad(EnumAppSide side) => side == EnumAppSide.Server;

        public override void StartServerSide(ICoreServerAPI api)
        {
            sapi = api;
            Afk.Clear(); Pending.Clear(); LastDamage.Clear(); LastEnd.Clear();

            config = api.LoadModConfig<AfkConfig>("afkmod.json") ?? new AfkConfig();
            api.StoreModConfig(config, "afkmod.json");

            ApplyPatches();
            api.Logger.Notification("[afkmod] geladen");

            api.ChatCommands.Create("afk")
                .WithDescription("AFK-Modus ein- oder ausschalten")
                .RequiresPrivilege(Privilege.chat)
                .RequiresPlayer()
                .HandleWith(OnCommand);

            api.Event.RegisterGameTickListener(OnTick, 200);
            api.Event.PlayerDisconnect += p => { Afk.Remove(p.PlayerUID); Pending.Remove(p.PlayerUID); };
            api.Event.PlayerDeath += (p, src) => { Afk.Remove(p.PlayerUID); Pending.Remove(p.PlayerUID); };
            api.Event.DidBreakBlock += (p, id, sel) => Stop(p, "Block abgebaut");
            api.Event.DidPlaceBlock += (p, id, sel, stack) => Stop(p, "Block platziert");
            api.Event.DidUseBlock += (p, sel) => Stop(p, "Block benutzt");
            api.Event.OnPlayerInteractEntity += OnInteractEntity;
        }

        void OnInteractEntity(Entity entity, IPlayer byPlayer, ItemSlot slot,
            Vintagestory.API.MathTools.Vec3d hitPosition, int mode, ref EnumHandling handling)
        {
            if (byPlayer is IServerPlayer p) Stop(p, "Interaktion");
        }

        TextCommandResult OnCommand(TextCommandCallingArgs args)
        {
            var player = args.Caller.Player as IServerPlayer;
            if (player == null) return TextCommandResult.Error("Nur für Spieler.");

            string uid = player.PlayerUID;
            if (Afk.Contains(uid))
            {
                Stop(player, "Befehl");
                return TextCommandResult.Success();
            }
            if (Pending.Remove(uid)) return TextCommandResult.Success("AFK abgebrochen.");

            long now = sapi.World.ElapsedMilliseconds;
            var e = player.Entity;

            if (!e.Alive) return TextCommandResult.Error("Du bist tot.");
            if (!e.OnGround || e.Swimming || e.MountedOn != null || e.IsOnFire)
                return TextCommandResult.Error("Stell dich sicher auf festen Boden (nicht schwimmen, reiten oder brennen).");

            long wait = Remaining(LastDamage, uid, config.KampfSperreSekunden, now);
            if (wait > 0) return TextCommandResult.Error($"Du hast gerade Schaden erlitten. Warte noch {wait} s.");
            wait = Remaining(LastEnd, uid, config.AbklingzeitSekunden, now);
            if (wait > 0) return TextCommandResult.Error($"Abklingzeit: noch {wait} s.");

            Pending[uid] = now + config.WartezeitSekunden * 1000L;
            return TextCommandResult.Success($"AFK in {config.WartezeitSekunden} s. Nicht bewegen!");
        }

        static long Remaining(Dictionary<string, long> times, string uid, int seconds, long now)
        {
            if (!times.TryGetValue(uid, out long t)) return 0;
            long left = t + seconds * 1000L - now;
            return left > 0 ? (left + 999) / 1000 : 0;
        }

        static bool HasInput(IServerPlayer player)
        {
            var c = player.Entity.ServerControls;
            return c.Forward || c.Backward || c.Left || c.Right || c.Jump
                || c.LeftMouseDown || c.RightMouseDown;
        }

        void OnTick(float dt)
        {
            if (Afk.Count == 0 && Pending.Count == 0) return;

            long now = sapi.World.ElapsedMilliseconds;
            foreach (IServerPlayer player in sapi.World.AllOnlinePlayers)
            {
                if (player.Entity == null) continue;
                string uid = player.PlayerUID;

                if (Afk.Contains(uid))
                {
                    if (HasInput(player)) Stop(player, "Bewegung");
                }
                else if (Pending.TryGetValue(uid, out long start))
                {
                    if (HasInput(player))
                    {
                        Pending.Remove(uid);
                        Tell(player, "AFK abgebrochen, du hast dich bewegt.");
                    }
                    else if (now >= start)
                    {
                        Pending.Remove(uid);
                        Afk.Add(uid);
                        Announce(player.PlayerName + " ist jetzt AFK.");
                    }
                }
            }
        }

        void Stop(IServerPlayer player, string reason)
        {
            if (!Afk.Remove(player.PlayerUID)) return;
            LastEnd[player.PlayerUID] = sapi.World.ElapsedMilliseconds;
            Announce(player.PlayerName + " ist nicht mehr AFK (" + reason + ").");
        }

        void Tell(IServerPlayer player, string text) =>
            player.SendMessage(GlobalConstants.GeneralChatGroup, text, EnumChatType.Notification);

        void Announce(string text) =>
            sapi.SendMessageToGroup(GlobalConstants.GeneralChatGroup, text, EnumChatType.Notification);

        // ---------------- Harmony-Patches ----------------

        void ApplyPatches()
        {
            try
            {
                Assembly lib = Assembly.Load("0Harmony");
                harmonyType = lib.GetType("HarmonyLib.Harmony", true);
                harmonyMethodType = lib.GetType("HarmonyLib.HarmonyMethod", true);
                harmony = Activator.CreateInstance(harmonyType, new object[] { HarmonyId });
                Unpatch();
            }
            catch (Exception ex)
            {
                sapi.Logger.Error("[afkmod] Harmony konnte nicht geladen werden, AFK-Schutz ist INAKTIV: " + ex);
                return;
            }

            const string ns = "Vintagestory.GameContent.";

            // Schaden (Tiere, Monster, Spieler, Sturz, Feuer, Ertrinken, Kälte, Hunger)
            Patch("Vintagestory.API.Common.EntityPlayer", "ShouldReceiveDamage",
                prefix: nameof(DamagePrefix), postfix: nameof(DamagePostfix));
            // Hunger
            Patch(ns + "EntityBehaviorHunger", "ReduceSaturation", prefix: nameof(HungerPrefix));
            // keine Gratis-Heilung während AFK
            Patch(ns + "EntityBehaviorHealth", "ApplyRegenAndHunger", prefix: nameof(SkipIfAfk));
            // Körpertemperatur und temporale Stabilität einfrieren
            Patch(ns + "EntityBehaviorBodyTemperature", "updateBodyTemperature",
                prefix: nameof(TempPrefix), postfix: nameof(TempPostfix));
            Patch(ns + "EntityBehaviorTemporalStabilityAffected", "OnGameTick",
                prefix: nameof(StabilityPrefix), postfix: nameof(StabilityPostfix));
            // Kreaturen sehen AFK-Spieler nicht (altes und neues KI-System)
            Patch(ns + "AiTaskBaseTargetable", "targetablePlayerMode", postfix: nameof(TargetOldPostfix));
            Patch(ns + "AiTaskBaseTargetableR", "TargetablePlayerMode", postfix: nameof(TargetNewPostfix));
        }

        void Patch(string typeName, string method, string prefix = null, string postfix = null)
        {
            try
            {
                Type type = FindType(typeName);
                MethodInfo target = type?.GetMethod(method, All | BindingFlags.DeclaredOnly);
                if (target == null)
                {
                    sapi.Logger.Error("[afkmod] Nicht gefunden: " + typeName + "." + method);
                    return;
                }
                MethodInfo patch = Array.Find(harmonyType.GetMethods(), m => m.Name == "Patch");
                var parameters = new object[patch.GetParameters().Length];
                parameters[0] = target;
                parameters[1] = Wrap(prefix);
                parameters[2] = Wrap(postfix);
                patch.Invoke(harmony, parameters);
            }
            catch (Exception ex)
            {
                sapi.Logger.Error("[afkmod] Patch fehlgeschlagen: " + typeName + "." + method + ": " + ex);
            }
        }

        object Wrap(string name) => name == null ? null : Activator.CreateInstance(
            harmonyMethodType, new object[] { typeof(AfkModSystem).GetMethod(name, All) });

        static Type FindType(string name)
        {
            foreach (Assembly assembly in AppDomain.CurrentDomain.GetAssemblies())
            {
                Type type = assembly.GetType(name);
                if (type != null) return type;
            }
            return null;
        }

        void Unpatch()
        {
            if (harmony != null) harmonyType.GetMethod("UnpatchAll", new[] { typeof(string) })
                .Invoke(harmony, new object[] { HarmonyId });
        }

        static bool IsAfk(Entity entity) =>
            entity is EntityPlayer p && entity.World.Side == EnumAppSide.Server && Afk.Contains(p.PlayerUID);

        static bool DamagePrefix(EntityPlayer __instance, DamageSource damageSource, ref bool __result)
        {
            if (!IsAfk(__instance) || damageSource?.Type == EnumDamageType.Heal) return true;
            __result = false;
            return false;
        }

        static void DamagePostfix(EntityPlayer __instance, DamageSource damageSource, float damage, bool __result)
        {
            if (!__result || damage <= 0 || __instance.World.Side != EnumAppSide.Server) return;
            if (damageSource.Type == EnumDamageType.Heal || damageSource.Type == EnumDamageType.Hunger) return;
            LastDamage[__instance.PlayerUID] = __instance.World.ElapsedMilliseconds;
            Pending.Remove(__instance.PlayerUID);
        }

        static bool HungerPrefix(EntityBehavior __instance, ref bool __result)
        {
            if (!IsAfk(__instance.entity)) return true;
            __result = false;
            return false;
        }

        static bool SkipIfAfk(EntityBehavior __instance) => !IsAfk(__instance.entity);

        static void TempPrefix(EntityBehavior __instance, out float? __state) =>
            __state = Read<float>(__instance, "CurBodyTemperature");

        static void TempPostfix(EntityBehavior __instance, float? __state) =>
            Restore(__instance, "CurBodyTemperature", __state);

        static void StabilityPrefix(EntityBehavior __instance, out double? __state) =>
            __state = Read<double>(__instance, "OwnStability");

        static void StabilityPostfix(EntityBehavior __instance, double? __state) =>
            Restore(__instance, "OwnStability", __state);

        static T? Read<T>(EntityBehavior behavior, string property) where T : struct
        {
            if (!IsAfk(behavior.entity)) return null;
            return (T?)behavior.GetType().GetProperty(property, All)?.GetValue(behavior);
        }

        static void Restore<T>(EntityBehavior behavior, string property, T? value) where T : struct
        {
            if (value.HasValue) behavior.GetType().GetProperty(property, All)?.SetValue(behavior, value.Value);
        }

        static void TargetOldPostfix(IPlayer player, ref bool __result)
        {
            if (player != null && Afk.Contains(player.PlayerUID)) __result = false;
        }

        static void TargetNewPostfix(EntityPlayer target, ref bool __result)
        {
            if (Afk.Contains(target.PlayerUID)) __result = false;
        }

        public override void Dispose()
        {
            Unpatch();
            Afk.Clear();
        }
    }
}
