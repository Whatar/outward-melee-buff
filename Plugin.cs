using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading;
using BepInEx.Configuration;
using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using UnityEngine;

namespace MeleeBuff
{
    [BepInPlugin(PluginGuid, PluginName, PluginVersion)]
    public sealed class Plugin : BaseUnityPlugin
    {
        public const string PluginGuid = "com.leona.meleebuff";
        public const string PluginName = "Melee Buff";
        public const string PluginVersion = "2.2.4";

        /// <summary>For Harmony postfix / diagnostics from nested patch classes.</summary>
        internal static ManualLogSource ModLog { get; private set; }

        private static ConfigEntry<bool> DumpReflectionEnabled;
        private static int _reflectionDumpRan;

        private Harmony _harmony;

        private void Awake()
        {
            ModLog = Logger;

            DumpReflectionEnabled = Config.Bind(
                "Debug",
                "DumpReflectionEnabled",
                false,
                "Dumps live reflection member/method candidates once during runtime (for removing fallbacks/try blocks).");

            LogWeaponDamageBuildDamageTarget();

            _harmony = new Harmony(PluginGuid);
            _harmony.PatchAll(typeof(Plugin).Assembly);
            Logger.LogInfo(
                $"Melee Buff {PluginVersion}: Harmony PatchAll. " +
                "Rage / Rage Amplified: +100% weapon damage, mana clamp, +1 HP/s, burnt (grey) health cleared on Rage start.");
        }

        private static void LogWeaponDamageBuildDamageTarget()
        {
            Type[] signature =
            {
                typeof(Weapon),
                typeof(Character),
                typeof(bool),
                typeof(DamageList).MakeByRefType(),
                typeof(float).MakeByRefType()
            };

            MethodBase m = AccessTools.Method(typeof(WeaponDamage), nameof(WeaponDamage.BuildDamage), signature);
            if (m == null)
            {
                ModLog.LogError(
                    "[MeleeBuff] WeaponDamage.BuildDamage(Weapon, Character, bool, ref DamageList, ref float) NOT FOUND — damage postfix will not apply. Candidates:");
                foreach (MethodInfo method in typeof(WeaponDamage).GetMethods(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static))
                {
                    if (method.Name != nameof(WeaponDamage.BuildDamage))
                        continue;
                    var ps = method.GetParameters();
                    ModLog.LogInfo(
                        $"[MeleeBuff]   {method}  // {string.Join(", ", ps.Select(p => p.ParameterType.Name))}");
                }

                return;
            }

            ModLog.LogInfo($"[MeleeBuff] BuildDamage Harmony target OK: {m.DeclaringType?.FullName}.{m.Name}");
        }

        /// <summary>
        /// Some hits go through <see cref="WeaponDamage.BuildDamage"/> (where we scale the outgoing <c>DamageList</c>),
        /// while others appear to go through <c>WeaponDamage.DamageMult</c>.
        /// Track whether we already applied BuildDamage scaling this frame to avoid double-dipping.
        /// </summary>
        private sealed class RageBuildDamageFrameState
        {
            public int LastFrame;
        }

        private static readonly ConditionalWeakTable<Character, RageBuildDamageFrameState> BuildDamageFrameApplied =
            new ConditionalWeakTable<Character, RageBuildDamageFrameState>();

        private static void MarkBuildDamageApplied(Character attacker)
        {
            if (attacker == null)
                return;

            if (!BuildDamageFrameApplied.TryGetValue(attacker, out var st))
            {
                st = new RageBuildDamageFrameState();
                BuildDamageFrameApplied.Add(attacker, st);
            }

            st.LastFrame = Time.frameCount;
        }

        private static bool WasBuildDamageAppliedThisFrame(Character attacker)
        {
            if (attacker == null)
                return false;

            return BuildDamageFrameApplied.TryGetValue(attacker, out var st) && st.LastFrame == Time.frameCount;
        }

        /// <summary>
        /// Prevent double-applying incoming damage halving if `Character.ProcessDamageReduction`
        /// happens multiple times for the same receiver in a single frame.
        /// </summary>
        private sealed class RageIncomingHalfFrameState
        {
            public int LastFrame;
        }

        private static readonly ConditionalWeakTable<Character, RageIncomingHalfFrameState> IncomingHalfFrameApplied =
            new ConditionalWeakTable<Character, RageIncomingHalfFrameState>();

        private static void MarkIncomingHalfApplied(Character receiver)
        {
            if (receiver == null)
                return;

            if (!IncomingHalfFrameApplied.TryGetValue(receiver, out var st))
            {
                st = new RageIncomingHalfFrameState();
                IncomingHalfFrameApplied.Add(receiver, st);
            }

            st.LastFrame = Time.frameCount;
        }

        private static bool WasIncomingHalfAppliedThisFrame(Character receiver)
        {
            if (receiver == null)
                return false;

            return IncomingHalfFrameApplied.TryGetValue(receiver, out var st) && st.LastFrame == Time.frameCount;
        }

        /// <summary>Rage passives, mana drain, burnt-health purge on Rage edge, and eligibility tracking.</summary>
        /// <remarks><c>Update</c> is inherited (e.g. <c>MonoBehaviour</c>); use the name string so the compiler does not require a direct member.</remarks>
        [HarmonyPatch(typeof(Character), "Update")]
        public static class CharacterRageHarmonyPatch
        {
            private static readonly ConditionalWeakTable<Character, RageEdgeState> EligibleEdge =
                new ConditionalWeakTable<Character, RageEdgeState>();

            private sealed class RageEdgeState
            {
                public bool WasEligible;
            }

            [HarmonyPostfix]
            public static void Postfix(Character __instance)
            {
                if (__instance == null)
                    return;

                bool eligible = CharacterUtils.IsBuffEligible(__instance);

                if (DumpReflectionEnabled != null && DumpReflectionEnabled.Value)
                    ReflectionDumper.TryDumpOnce(__instance);

                if (!EligibleEdge.TryGetValue(__instance, out var edge))
                {
                    edge = new RageEdgeState();
                    EligibleEdge.Add(__instance, edge);
                }

                if (eligible && !edge.WasEligible)
                    RageBurntHealth.ResetGreyHealth(__instance);

                edge.WasEligible = eligible;

                float dt = Time.deltaTime;
                PassiveBuffEffects.Tick(__instance, eligible, dt);
                if (eligible)
                    RageManaDrain.ForceZeroMana(__instance);
            }
        }

        /// <summary>
        /// Weapon hits: <see cref="WeaponDamage.BuildDamage"/> fills a <c>DamageList</c>; we add 100% of each amount while Raging.
        /// </summary>
        /// <remarks><c>ref</c> parameter types cannot use <c>MakeByRefType()</c> inside <c>[HarmonyPatch(...)]</c> (not compile-time constant). Use <see cref="HarmonyLib.AccessTools"/> instead.</remarks>
        [HarmonyPatch]
        public static class WeaponDamageRageHarmonyPatch
        {
            private const int MaxBuildDamageDiagSamples = int.MaxValue; // Full logging (effectively no cap).
            private static int _buildDamageDiagCount;

            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(WeaponDamage),
                    nameof(WeaponDamage.BuildDamage),
                    new[]
                    {
                        typeof(Weapon),
                        typeof(Character),
                        typeof(bool),
                        typeof(DamageList).MakeByRefType(),
                        typeof(float).MakeByRefType()
                    });
            }

            [HarmonyPostfix]
            public static void Postfix(
                Weapon _weapon,
                Character _targetCharacter,
                bool _isSkillOrShield,
                ref DamageList _list,
                ref float _knockback)
            {
                bool diag = Interlocked.Increment(ref _buildDamageDiagCount) <= MaxBuildDamageDiagSamples;

                if (_weapon == null)
                {
                    if (diag)
                        ModLog.LogWarning("[MeleeBuff][BuildDamage] _weapon is null");
                    return;
                }

                Character attacker = _weapon.OwnerCharacter;
                bool isPlayer = attacker != null && CharacterUtils.IsPlayer(attacker);
                bool hasRage = attacker != null && CharacterUtils.HasRageStatus(attacker);
                bool eligible = CharacterUtils.IsBuffEligible(attacker);

                int listCount = -1;
                float totalDamage = -1f;
                if (_list != null)
                {
                    totalDamage = _list.TotalDamage;
                    listCount = _list.List != null ? _list.List.Count : -1;
                }

                float afterTotalDamage = totalDamage;
                float beforeRow0Damage = -1f;
                float afterRow0Damage = -1f;
                string row0Type = null;
                bool row0IsValueType = false;

                if (eligible)
                {
                    var list = _list.List;
                    if (list != null && list.Count > 0 && list[0] != null)
                    {
                        beforeRow0Damage = list[0].Damage;
                        row0Type = list[0].GetType().FullName;
                        row0IsValueType = list[0].GetType().IsValueType;
                    }

                    int scaledRows = DamageUtils.AddHundredPercentToDamageList(_list);
                    afterTotalDamage = _list.TotalDamage;
                    MarkBuildDamageApplied(attacker);

                    var list2 = _list.List;
                    if (list2 != null && list2.Count > 0 && list2[0] != null)
                        afterRow0Damage = list2[0].Damage;

                    if (diag)
                    {
                        ModLog.LogInfo(
                            "[MeleeBuff][BuildDamage][diagRow0] " +
                            $"scaledRows={scaledRows} beforeTotal={totalDamage} afterTotal={afterTotalDamage} " +
                            $"row0Before={beforeRow0Damage} row0After={afterRow0Damage} row0Type={row0Type} row0IsValueType={row0IsValueType}");
                    }
                }
                else
                {
                    if (diag)
                        ModLog.LogInfo(
                            "[MeleeBuff][BuildDamage] eligible=false => no scaling " +
                            $"listCount={listCount} totalDamage={totalDamage}");
                }

                if (diag)
                {
                    ModLog.LogInfo(
                        "[MeleeBuff][BuildDamage] " +
                        $"weapon={_weapon.name} skillOrShield={_isSkillOrShield} " +
                        $"targetChar={_targetCharacter?.GetType().Name ?? "null"} " +
                        $"attackerNull={attacker == null} attackerType={attacker?.GetType().Name ?? "null"} " +
                        $"isPlayer={isPlayer} hasRageStatus={hasRage} eligible={eligible} " +
                        $"listNull={_list == null} listCount={listCount} totalDamage={totalDamage} " +
                        $"afterTotalDamage={afterTotalDamage} row0Before={beforeRow0Damage} row0After={afterRow0Damage} row0Type={row0Type}");
                }
            }
        }

        /// <summary>
        /// Basic attacks appear to bypass <see cref="WeaponDamage.BuildDamage"/> (in your diagnostics),
        /// so apply the Rage +100% weapon damage via <c>WeaponDamage.DamageMult(Character, bool)</c>.
        /// </summary>
        [HarmonyPatch]
        public static class WeaponDamageDamageMultRageHarmonyPatch
        {
            private static MethodBase TargetMethod()
            {
                return AccessTools.Method(
                    typeof(WeaponDamage),
                    nameof(WeaponDamage.DamageMult),
                    new[]
                    {
                        typeof(Character),
                        typeof(bool),
                    });
            }

            [HarmonyPostfix]
            public static void Postfix(
                Character _targetCharacter,
                bool _isSkill,
                ref float __result)
            {
                // Important: log immediately so we can tell whether basic attacks ever reach this method.
                ModLog.LogInfo(
                    $"[MeleeBuff][DamageMult][start] targetChar={_targetCharacter?.GetType().Name ?? "null"} " +
                    $"isSkill={_isSkill} beforeMult={__result}");

                if (_targetCharacter == null)
                    return;

                bool eligible = CharacterUtils.IsBuffEligible(_targetCharacter);
                if (!eligible)
                    return;

                // If this frame already went through BuildDamage scaling, don't double the multiplier.
                if (WasBuildDamageAppliedThisFrame(_targetCharacter))
                    return;

                float before = __result;
                __result = before + before;

                ModLog.LogInfo(
                    $"[MeleeBuff][DamageMult] " +
                    $"targetCharacter={_targetCharacter.GetType().Name} isSkill={_isSkill} beforeMult={before} afterMult={__result}");
            }
        }

        /// <summary>
        /// Basic attacks appear to bypass the <see cref="WeaponDamage"/>-level hooks.
        /// Log the <see cref="Character"/> damage intake pipeline so we can see where basics go.
        /// </summary>
        [HarmonyPatch]
        public static class CharacterDamageReceiveLoggingHarmonyPatch
        {
            private static MethodBase TargetMethodReceiveHitDamageList()
            {
                // DamageList ReceiveHit(UnityEngine.Object, DamageList, Vector3, Vector3, Single, Single, Character, Single, Boolean)
                return AccessTools.Method(
                    typeof(Character),
                    "ReceiveHit",
                    new[]
                    {
                        typeof(UnityEngine.Object),
                        typeof(DamageList),
                        typeof(Vector3),
                        typeof(Vector3),
                        typeof(float),
                        typeof(float),
                        typeof(Character),
                        typeof(float),
                        typeof(bool)
                    });
            }

            private static MethodBase TargetMethodProcessDamageReduction()
            {
                // Void ProcessDamageReduction(Weapon, DamageList, Boolean)
                return AccessTools.Method(
                    typeof(Character),
                    "ProcessDamageReduction",
                    new[]
                    {
                        typeof(Weapon),
                        typeof(DamageList),
                        typeof(bool)
                    });
            }

            private static MethodBase TargetMethodOnReceiveHit()
            {
                // Void OnReceiveHit(Weapon, Single, DamageList, Vector3, Vector3, Single, Single, Character, Single)
                return AccessTools.Method(
                    typeof(Character),
                    "OnReceiveHit",
                    new[]
                    {
                        typeof(Weapon),
                        typeof(float),
                        typeof(DamageList),
                        typeof(Vector3),
                        typeof(Vector3),
                        typeof(float),
                        typeof(float),
                        typeof(Character),
                        typeof(float)
                    });
            }

            // ReceiveHit(...) -> returns a DamageList.
            public static MethodBase TargetMethod()
            {
                // HarmonyPatch requires one TargetMethod; we patch ReceiveHit (the others are separate nested patches below).
                return TargetMethodReceiveHitDamageList();
            }

            [HarmonyPrefix]
            public static void Prefix(
                UnityEngine.Object __0,
                DamageList __1,
                Vector3 __2,
                Vector3 __3,
                float __4,
                float __5,
                Character __6,
                float __7,
                bool __8,
                out float __state)
            {
                __state = __1?.TotalDamage ?? -1f;

                bool eligible = __6 != null && CharacterUtils.IsBuffEligible(__6);
                bool weaponSource = __0 != null
                    && __0.GetType().Name.IndexOf("Weapon", StringComparison.OrdinalIgnoreCase) >= 0;

                // Doubling is applied earlier in ProcessDamageReduction prefix now.
                // Keep these as "0" for visibility that ReceiveHitPrefix is no longer mutating DamageList.
                int scaledRows = 0;
                float totalAfterDoubling = __state;

                int listCount = __1?.List != null ? __1.List.Count : -1;
                float row0 = -1f;
                if (__1?.List != null && __1.List.Count > 0 && __1.List[0] != null)
                    row0 = __1.List[0].Damage;

                ModLog.LogInfo(
                    "[MeleeBuff][ReceiveHitPrefix] " +
                    $"attacker={(__6 == null ? "null" : __6.GetType().Name)} eligible={eligible} " +
                    $"hitInventory={__8} sourceType={(__0 == null ? "null" : __0.GetType().Name)} " +
                    $"totalBefore={__state} listCount={listCount} row0={row0} " +
                    $"rageDoubledRows={scaledRows} totalAfterDoubling={totalAfterDoubling}");
            }

            [HarmonyPostfix]
            public static void Postfix(
                UnityEngine.Object __0,
                DamageList __1,
                Vector3 __2,
                Vector3 __3,
                float __4,
                float __5,
                Character __6,
                float __7,
                bool __8,
                DamageList __result,
                float __state)
            {
                float totalAfter = __result?.TotalDamage ?? -1f;
                ModLog.LogInfo(
                    "[MeleeBuff][ReceiveHitPostfix] " +
                    $"attacker={(__6 == null ? "null" : __6.GetType().Name)} hitInventory={__8} " +
                    $"totalBefore={__state} totalAfter={totalAfter}");
            }

            // ProcessDamageReduction(Weapon, DamageList, Boolean) -> use a separate patch class.
            [HarmonyPatch]
            public static class ProcessDamageReductionPatch
            {
                public static MethodBase TargetMethod()
                {
                    return TargetMethodProcessDamageReduction();
                }

                [HarmonyPrefix]
                public static void Prefix(Character __instance, Weapon __0, DamageList __1, bool __2, out float __state)
                {
                    __state = __1?.TotalDamage ?? -1f;

                    // Outgoing doubling for basic attacks needs to happen before the first damage reduction pass.
                    // ProcessDamageReduction's bool param appears to be "isSkill"/"isSpecial": basics are flag=false in your logs.
                    Character attacker = __0 != null ? __0.OwnerCharacter : null;
                    bool eligibleAttacker = attacker != null && CharacterUtils.IsBuffEligible(attacker);

                    bool isSkillLike = __2;
                    bool shouldDoubleBasics = eligibleAttacker && !isSkillLike && !WasBuildDamageAppliedThisFrame(attacker);

                    int scaledRows = 0;
                    if (shouldDoubleBasics && __1 != null)
                    {
                        scaledRows = DamageUtils.AddHundredPercentToDamageList(__1);
                        __state = __1?.TotalDamage ?? __state;
                        // Mark so later scaling paths (if any) don't double-dip.
                        MarkBuildDamageApplied(attacker);
                    }

                    bool eligible = __instance != null && CharacterUtils.IsBuffEligible(__instance);

                    ModLog.LogInfo(
                        "[MeleeBuff][ProcessDamageReduction][before] " +
                        $"weapon={(__0 == null ? "null" : __0.name)} eligibleInstance={eligible} eligibleAttacker={eligibleAttacker} " +
                        $"flag={__2} shouldDoubleBasics={shouldDoubleBasics} scaledRows={scaledRows} total={__state}");
                }

                [HarmonyPostfix]
                public static void Postfix(Character __instance, Weapon __0, DamageList __1, bool __2, float __state)
                {
                    // Apply "incoming half damage" when the receiver is enraged.
                    bool eligible = __instance != null && CharacterUtils.IsBuffEligible(__instance);
                    if (eligible && !WasIncomingHalfAppliedThisFrame(__instance))
                    {
                        var list = __1?.List;
                        if (list != null)
                        {
                            for (int i = 0; i < list.Count; i++)
                            {
                                DamageType entry = list[i];
                                if (entry == null)
                                    continue;
                                entry.Damage *= 0.5f;
                            }
                        }

                        MarkIncomingHalfApplied(__instance);
                    }

                    float totalAfter = __1?.TotalDamage ?? -1f;
                    ModLog.LogInfo(
                        "[MeleeBuff][ProcessDamageReduction][after] " +
                        $"weapon={(__0 == null ? "null" : __0.name)} flag={__2} totalBefore={__state} totalAfter={totalAfter}");
                }
            }

            // OnReceiveHit(...) -> log DamageList + attacker eligibility.
            [HarmonyPatch]
            public static class OnReceiveHitPatch
            {
                public static MethodBase TargetMethod()
                {
                    return TargetMethodOnReceiveHit();
                }

                [HarmonyPrefix]
                public static void Prefix(
                    Weapon __0,
                    float __1,
                    DamageList __2,
                    Vector3 __3,
                    Vector3 __4,
                    float __5,
                    float __6,
                    Character __7,
                    float __8)
                {
                    bool eligible = __7 != null && CharacterUtils.IsBuffEligible(__7);
                    float total = __2?.TotalDamage ?? -1f;
                    int listCount = __2?.List != null ? __2.List.Count : -1;

                    ModLog.LogInfo(
                        "[MeleeBuff][OnReceiveHit] " +
                        $"attacker={(__7 == null ? "null" : __7.GetType().Name)} eligible={eligible} " +
                        $"weapon={(__0 == null ? "null" : __0.name)} total={total} listCount={listCount} f0={__1} f1={__5} f2={__6} f3={__8}");
                }
            }
        }

        private static class CharacterUtils
        {
            /// <summary>Vanilla boon names as listed in game/mod resources (no alternates, no config).</summary>
            private static readonly string[] RageStatusIdentifiers =
            {
                "Rage",
                "Rage Amplified"
            };

            public static bool IsCharacterLike(object obj)
            {
                if (obj == null)
                    return false;

                string name = obj.GetType().Name;
                return name.IndexOf("Character", StringComparison.OrdinalIgnoreCase) >= 0
                    || name.IndexOf("CharacterStats", StringComparison.OrdinalIgnoreCase) >= 0;
            }

            public static bool IsPlayer(object obj)
            {
                if (obj == null)
                    return false;

                string typeName = obj.GetType().Name;
                if (typeName.IndexOf("Player", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                // Outward build (from your dump): `IsLocalPlayer` is the reliable gate for player objects.
                return TryGetBoolMember(obj, "IsLocalPlayer", out bool isLocal) && isLocal;
            }

            /// <summary>Player has vanilla <b>Rage</b> or <b>Rage Amplified</b> boon. And less than 50 max mana.</summary>
            public static bool IsBuffEligible(object obj)
            {
                // Effect requires strictly less than 50 max mana (your comment + expected behavior).
                if (!IsPlayer(obj) || GetMaxMana(obj) >= 50f)
                    return false;

                return HasRageStatus(obj);
            }

            public static float GetMaxMana(object obj)
            {
                if (obj == null)
                    return 0f;

                // Outward build (from your dump): `Stats.MaxMana` is the canonical max-mana source.
                object stats = ReflectionUtils.GetMemberValue(obj, "Stats");
                if (stats == null)
                    return 0f;

                object raw = ReflectionUtils.GetMemberValue(stats, "MaxMana");
                return ConvertNumeric(raw, out float v) ? v : 0f;
            }

            private static bool ConvertNumeric(object raw, out float value)
            {
                value = 0f;
                if (raw == null)
                    return false;

                // Fast paths first (common numeric cases).
                if (raw is float f) { value = f; return true; }
                if (raw is double d) { value = (float)d; return true; }
                if (raw is int i) { value = i; return true; }

                if (raw is uint ui) { value = ui; return true; }
                if (raw is long l) { value = l; return true; }
                if (raw is ulong ul) { value = ul > (ulong)int.MaxValue ? float.MaxValue : (float)ul; return true; }
                if (raw is short s) { value = s; return true; }
                if (raw is ushort us) { value = us; return true; }
                if (raw is byte b) { value = b; return true; }
                if (raw is sbyte sb) { value = sb; return true; }
                if (raw is decimal m) { value = (float)m; return true; }

                if (raw is string str)
                    return float.TryParse(
                        str,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out value);

                return false;
            }

            public static bool HasRageStatus(object characterLike)
            {
                object manager = GetStatusEffectManager(characterLike);
                if (manager == null)
                    return false;

                foreach (string id in RageStatusIdentifiers)
                {
                    if (ManagerKnowsStatus(manager, id))
                        return true;
                }

                return false;
            }

            private static object GetStatusEffectManager(object characterLike)
            {
                // Outward build (from your dump): `StatusEffectMngr` is the manager instance.
                return ReflectionUtils.GetMemberValue(characterLike, "StatusEffectMngr");
            }

            private static bool ManagerKnowsStatus(object manager, string identifier)
            {
                object r1 = ReflectionUtils.InvokeMethodWithArgs(manager, "HasStatusEffect", identifier);
                if (r1 is bool b1 && b1)
                    return true;

                return false;
            }

            private static bool TryGetBoolMember(object obj, string name, out bool value)
            {
                value = false;
                object raw = ReflectionUtils.GetMemberValue(obj, name);
                if (raw is bool b)
                {
                    value = b;
                    return true;
                }
                return false;
            }

        }

        /// <summary>While Rage is active, force current/burnt mana fields to zero each frame (Outward uses several names).</summary>
        private static class RageManaDrain
        {
            public static void ForceZeroMana(object character)
            {
                if (character == null)
                    return;

                // Outward build (from your dump): mana lives on `Character.Stats` as `m_mana` / `m_burntMana`.
                object stats = ReflectionUtils.GetMemberValue(character, "Stats");
                if (stats == null)
                    return;

                ReflectionUtils.SetMemberValue(stats, "m_mana", 0f);
                ReflectionUtils.SetMemberValue(stats, "m_burntMana", 0f);
            }
        }

        /// <summary>Outward tracks injured max HP as <see cref="CharacterStats.BurntHealth"/> (grey portion of the bar).</summary>
        private static class RageBurntHealth
        {
            public static void ResetGreyHealth(Character character)
            {
                if (character == null)
                    return;

                CharacterStats core = character.Stats;
                if (core != null)
                    TryRestoreAllBurnt(core);

                PlayerCharacterStats playerStats = character.PlayerStats;
                if (playerStats != null && !ReferenceEquals(playerStats, core))
                    TryRestoreAllBurnt(playerStats);
            }

            private static void TryRestoreAllBurnt(CharacterStats stats)
            {
                float burnt = stats.BurntHealth;
                if (burnt <= 0.0001f)
                    return;

                stats.RestoreBurntHealth(burnt, true);
                burnt = stats.BurntHealth;
                if (burnt > 0.0001f)
                    stats.RestoreBurntHealth(burnt, false);
            }
        }

        private static class DamageUtils
        {
            /// <summary>
            /// Add 100% of each amount (×2) on Outward’s <see cref="DamageList"/> rows (<see cref="DamageList.List"/> / <see cref="DamageType.Damage"/>)
            /// after <see cref="WeaponDamage.BuildDamage"/> — only mutates the list for this hit, not the weapon asset.
            /// </summary>
            /// <returns>Number of <see cref="DamageType"/> rows scaled (non-null entries in <see cref="DamageList.List"/>).</returns>
            public static int AddHundredPercentToDamageList(DamageList damageList)
            {
                if (damageList == null)
                    return 0;

                var list = damageList.List;
                if (list == null)
                    return 0;

                int scaled = 0;
                for (int i = 0; i < list.Count; i++)
                {
                    DamageType entry = list[i];
                    if (entry == null)
                        continue;
                    entry.Damage += entry.Damage;
                    scaled++;
                }

                return scaled;
            }
        }

        /// <summary>
        /// While <see cref="CharacterUtils.IsBuffEligible"/> (vanilla <b>Rage</b> / <b>Rage Amplified</b> on a player): +1 HP/s, +25% stamina regen.
        /// </summary>
        private static class PassiveBuffEffects
        {
            private delegate bool TryFindFloatStatMember(object character, out object target, out string memberName, out float baseline);

            private const float RegenPerSecondWhileRage = 1f;
            private const float StaminaRegenMultiplier = 1.25f;

            private static readonly Dictionary<int, FloatStatSnap> StaminaRegenSnaps = new Dictionary<int, FloatStatSnap>();

            private sealed class FloatStatSnap
            {
                public object Target;
                public string MemberName;
                public float Baseline;
            }

            public static void Tick(object character, bool eligible, float deltaTime)
            {
                if (character == null)
                    return;

                int id = character.GetHashCode();

                if (!eligible)
                {
                    RestoreFloatStat(StaminaRegenSnaps, id);
                    return;
                }

                if (deltaTime > 0f && deltaTime < 2f)
                    ApplySignedHealthPerSecond(character, RegenPerSecondWhileRage * deltaTime);

                ApplyStaminaRegenBuff(character, id);
            }

            private static void RestoreFloatStat(Dictionary<int, FloatStatSnap> dict, int id)
            {
                if (!dict.TryGetValue(id, out var snap))
                    return;

                if (snap.Target != null && !string.IsNullOrEmpty(snap.MemberName))
                    ReflectionUtils.SetMemberValue(snap.Target, snap.MemberName, ConvertNumeric(snap.Target, snap.MemberName, snap.Baseline));

                dict.Remove(id);
            }

            /// <summary>Positive = heal, negative = damage (Outward HP fields); methods only tried for healing.</summary>
            private static void ApplySignedHealthPerSecond(object character, float signedAmount)
            {
                if (signedAmount == 0f)
                    return;

                if (signedAmount > 0f)
                {
                    if (TryModifyHealthViaFields(character, signedAmount))
                        return;

                    TryHealViaMethods(character, signedAmount);
                    return;
                }

                TryModifyHealthViaFields(character, signedAmount);
            }

            private static bool TryHealViaMethods(object character, float amount)
            {
                string[] names = { "AddHealth", "Heal", "RestoreHealth", "ReceiveHeal", "ChangeHealth", "AddVitality" };
                foreach (var name in names)
                {
                    if (ReflectionUtils.TryInvokeMethodWithOneNumericArg(character, name, amount))
                        return true;
                }

                return false;
            }

            private static bool TryModifyHealthViaFields(object character, float delta)
            {
                if (delta == 0f)
                    return false;

                // Outward build (from your dump): current/max HP live on `Character.Stats`.
                object stats = ReflectionUtils.GetMemberValue(character, "Stats");
                if (stats == null)
                    return false;

                if (!TryReadNumeric(stats, "CurrentHealth", out float cur) || cur < 0f)
                    return false;

                if (!TryReadNumeric(stats, "MaxHealth", out float max) || max <= 0f)
                    return false;

                float next = cur + delta;
                if (delta > 0f)
                {
                    if (cur >= max)
                        return false;
                    next = Mathf.Min(next, max);
                }
                else
                {
                    next = Mathf.Max(0f, next);
                }

                return ReflectionUtils.SetMemberValue(stats, "CurrentHealth", ConvertNumeric(stats, "CurrentHealth", next));
            }

            private static object ConvertNumeric(object target, string memberName, float value)
            {
                var type = target.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var prop = type.GetProperty(memberName, flags);
                if (prop != null)
                {
                    if (prop.PropertyType == typeof(int))
                        return (int)value;
                    if (prop.PropertyType == typeof(float))
                        return value;
                    if (prop.PropertyType == typeof(double))
                        return (double)value;
                }

                var field = type.GetField(memberName, flags);
                if (field != null)
                {
                    if (field.FieldType == typeof(int))
                        return (int)value;
                    if (field.FieldType == typeof(float))
                        return value;
                    if (field.FieldType == typeof(double))
                        return (double)value;
                }

                return value;
            }

            private static bool TryReadNumeric(object target, string memberName, out float value)
            {
                value = 0f;
                object raw = ReflectionUtils.GetMemberValue(target, memberName);
                if (raw == null)
                    return false;
                if (raw is float f)
                {
                    value = f;
                    return true;
                }

                if (raw is int i)
                {
                    value = i;
                    return true;
                }

                if (raw is double d)
                {
                    value = (float)d;
                    return true;
                }

                return float.TryParse(raw.ToString(), out value);
            }

            private static void ApplyStaminaRegenBuff(object character, int id)
            {
                ApplyScaledFloatStat(character, id, StaminaRegenSnaps, TryFindStaminaRegenMember, StaminaRegenMultiplier);
            }

            private static void ApplyScaledFloatStat(
                object character,
                int id,
                Dictionary<int, FloatStatSnap> dict,
                TryFindFloatStatMember finder,
                float multiplier)
            {
                if (!dict.TryGetValue(id, out var snap) || snap.Target == null)
                {
                    if (!finder(character, out object target, out string member, out float baseline))
                        return;

                    snap = new FloatStatSnap
                    {
                        Target = target,
                        MemberName = member,
                        Baseline = baseline
                    };
                    dict[id] = snap;
                }

                float desired = snap.Baseline * multiplier;
                ReflectionUtils.SetMemberValue(snap.Target, snap.MemberName, ConvertNumeric(snap.Target, snap.MemberName, desired));
            }

            private static bool TryFindStaminaRegenMember(object character, out object target, out string memberName, out float baseline)
            {
                // Outward build (from your dump): stamina regen lives on `Character.Stats.StaminaRegen`.
                // If it is read-only in this build, we won't arm the snap (safer than trying to set init-only members).
                target = null;
                memberName = null;
                baseline = 0f;

                object stats = ReflectionUtils.GetMemberValue(character, "Stats");
                if (stats == null)
                    return false;

                if (!TryReadNumeric(stats, "StaminaRegen", out float v) || v < 0f)
                    return false;

                var type = stats.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var prop = type.GetProperty("StaminaRegen", flags);
                if (prop != null)
                {
                    if (!prop.CanWrite)
                        return false;
                }
                else
                {
                    var field = type.GetField("StaminaRegen", flags);
                    if (field == null || field.IsInitOnly)
                        return false;
                }

                target = stats;
                memberName = "StaminaRegen";
                baseline = v;
                return true;
            }
        }

        /// <summary>
        /// Runtime dump to identify the *actual* member/method names/types present in this game build.
        /// After you paste logs, we can remove the fallback chains/try-catch guesswork and make the hooks deterministic.
        /// </summary>
        private static class ReflectionDumper
        {
            // Note: hardcoded candidates = exactly the ones currently used by CharacterUtils / RageManaDrain / PassiveBuffEffects.
            private static readonly string[] StatsCandidates = { "Stats", "CharacterStats", "m_stats" };
            private static readonly string[] OwnerCandidates = { "OwnerCharacter", "Owner", "m_owner" };
            private static readonly string[] BoolPlayerCandidates =
            {
                "IsPlayer",
                "IsLocalPlayer",
                "IsPlayerControlled",
                "OwnerPlayer"
            };
            private static readonly string[] StatusEffectManagerCandidates =
            {
                "StatusEffectMngr",
                "StatusEffectManager",
                "m_statusEffectMngr",
                "m_statusEffectManager"
            };
            private static readonly string[] MaxManaCandidates =
            {
                "MaxMana",
                "MaximumMana",
                "BaseMaxMana",
                "ActiveMaxMana",
                "ManaPoint",
                "ManaPoints",
                "ManaCap",
                "MaxManaPoints",
                "m_maxMana",
                "m_maximumMana",
                "m_baseMaxMana",
                "m_activeMaxMana",
                "m_manaPoint",
                "m_manaPoints",
                "m_manaCap",
                "m_maxManaPoints"
            };
            private static readonly string[] RageStatusIdentifiers = { "Rage", "Rage Amplified" };
            private static readonly string[] CurrentManaCandidates = { "CurrentMana", "Mana", "m_mana", "m_currentMana" };
            private static readonly string[] BurntManaCandidates = { "BurntMana", "m_burntMana" };

            private static readonly string[] MoveSpeedCandidates =
            {
                "MovementSpeed", "MoveSpeed", "m_movementSpeed", "m_moveSpeed",
                "WalkSpeed", "BaseMoveSpeed", "m_walkSpeed", "Speed", "MoveModifier"
            };

            private static readonly string[] StaminaRegenCandidates =
            {
                "StaminaRegen", "m_staminaRegen", "StaminaRegeneration", "StaminaRecovery", "StaminaRecoverRate",
                "PassiveStaminaRegen", "StaminaRegenRate", "BaseStaminaRegen", "StaminaGainPerSecond", "m_staminaRecovery",
                "StaminaRecharge", "StaminaRegenModifier", "BonusStaminaRegen"
            };

            private static readonly string[] CurHealthCandidates = { "CurrentHealth", "Health", "HP", "m_currentHealth", "m_health", "Vitality", "m_vitality" };
            private static readonly string[] MaxHealthCandidates = { "MaxHealth", "MaximumHealth", "m_maxHealth", "MaxVitality", "m_maxVitality" };
            private static readonly string[] HealMethodCandidates =
            {
                "AddHealth", "Heal", "RestoreHealth", "ReceiveHeal", "ChangeHealth", "AddVitality"
            };

            public static void TryDumpOnce(Character character)
            {
                if (character == null)
                    return;

                if (Interlocked.Exchange(ref _reflectionDumpRan, 1) != 0)
                    return;

                Dump(character);
            }

            private static void Dump(object character)
            {
                try
                {
                    const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                    ModLog.LogInfo(
                        "[MeleeBuff][ReflectionDump][begin] " +
                        $"characterType={character.GetType().FullName}");

                    // 1) Stats root discovery (used by GetMaxMana / RageManaDrain / PassiveBuffEffects)
                    object statsRoot = null;
                    string statsRootMember = null;
                    foreach (var n in StatsCandidates)
                    {
                        if (TryReadMemberValue(character, n, out var raw, out _, out _, out var err) && raw != null)
                        {
                            statsRoot = raw;
                            statsRootMember = n;
                            break;
                        }
                    }

                    ModLog.LogInfo(
                        "[MeleeBuff][ReflectionDump][statsRoot] chosen=" +
                        $"{(statsRootMember ?? "null")} statsRootType={(statsRoot == null ? "null" : statsRoot.GetType().FullName)}");

                    // 2) BoolPlayer / Owner candidates
                    foreach (var n in BoolPlayerCandidates)
                    {
                        if (TryReadMemberValue(character, n, out var raw, out var memberType, out _, out var err))
                        {
                            ModLog.LogInfo(
                                $"[MeleeBuff][ReflectionDump][boolPlayer] {n} found memberType={memberType?.FullName ?? "null"} value={FormatValue(raw)} err={(err ?? "none")}");
                        }
                        else
                        {
                            ModLog.LogInfo($"[MeleeBuff][ReflectionDump][boolPlayer] {n} NOTFOUND");
                        }
                    }

                    foreach (var n in OwnerCandidates)
                    {
                        if (TryReadMemberValue(character, n, out var raw, out var memberType, out _, out var err) && raw != null)
                        {
                            ModLog.LogInfo(
                                $"[MeleeBuff][ReflectionDump][owner] {n} valueType={memberType?.FullName ?? "null"} valueTypeActual={raw.GetType().FullName} err={(err ?? "none")}");
                        }
                        else if (TryHasMember(character, n, flags, out _))
                        {
                            ModLog.LogInfo($"[MeleeBuff][ReflectionDump][owner] {n} FOUND but value=null err={(err ?? "none")}");
                        }
                        else
                        {
                            ModLog.LogInfo($"[MeleeBuff][ReflectionDump][owner] {n} NOTFOUND");
                        }
                    }

                    // 3) StatusEffectManager
                    object statusManager = null;
                    string statusManagerMember = null;
                    Type statusManagerMemberType = null;
                    foreach (var n in StatusEffectManagerCandidates)
                    {
                        if (TryReadMemberValue(character, n, out var raw, out var memberType, out _, out var err))
                        {
                            if (statusManagerMember == null)
                            {
                                statusManagerMember = n;
                                statusManagerMemberType = memberType;
                            }

                            ModLog.LogInfo(
                                $"[MeleeBuff][ReflectionDump][statusManager] candidate={n} memberType={memberType?.FullName ?? "null"} " +
                                $"value={(raw == null ? "null" : raw.GetType().FullName)} valueFormatted={FormatValue(raw)} err={(err ?? "none")}");

                            if (statusManager == null && raw != null)
                                statusManager = raw;
                        }
                        else
                        {
                            ModLog.LogInfo($"[MeleeBuff][ReflectionDump][statusManager] candidate={n} NOTFOUND");
                        }
                    }

                    ModLog.LogInfo(
                        "[MeleeBuff][ReflectionDump][statusManager] chosen=" +
                        $"{(statusManagerMember ?? "null")} managerValueType={(statusManager == null ? "null" : statusManager.GetType().FullName)} managerDeclaredType={(statusManagerMemberType == null ? "null" : statusManagerMemberType.FullName)}");

                    if (statusManager != null)
                    {
                        DumpMethodOverloads(statusManager, "HasStatusEffect", null);
                        DumpMethodOverloads(statusManager, "HasStatus", null);

                        foreach (var id in RageStatusIdentifiers)
                        {
                            // We can't safely invoke arbitrary overloads without reproducing the fallback logic,
                            // so just dump that the methods exist; actual true/false will be obvious from gameplay.
                            ModLog.LogInfo($"[MeleeBuff][ReflectionDump][rageStatusId] identifier=\"{id}\"");
                        }
                    }
                    else
                    {
                        DumpMethodOverloadsOnType(statusManagerMemberType, "HasStatusEffect", null);
                        DumpMethodOverloadsOnType(statusManagerMemberType, "HasStatus", null);
                    }

                    // 4) MaxMana resolution (character then stats root)
                    bool foundMaxMana = false;
                    float maxManaValue = 0f;
                    string maxManaMember = null;
                    string maxManaFromRoot = null;

                    foreach (var root in new[] { (object)character, statsRoot })
                    {
                        if (root == null)
                            continue;
                        foreach (var n in MaxManaCandidates)
                        {
                            if (!TryReadMemberValue(root, n, out var raw, out _, out _, out var errRead))
                                continue;

                            if (TryConvertNumeric(raw, out var f))
                            {
                                foundMaxMana = true;
                                maxManaValue = f;
                                maxManaMember = n;
                                maxManaFromRoot = ReferenceEquals(root, character) ? "character" : "statsRoot";
                                ModLog.LogInfo(
                                    $"[MeleeBuff][ReflectionDump][maxMana] found root={maxManaFromRoot} member={n} value={f} err={(errRead ?? "none")}");
                                goto maxManaDone;
                            }
                        }
                    }

                maxManaDone:
                    if (!foundMaxMana)
                        ModLog.LogInfo("[MeleeBuff][ReflectionDump][maxMana] no numeric member found in candidates");

                    // 5) Mana members (character and stats root)
                    foreach (var root in new[] { (object)character, statsRoot })
                    {
                        if (root == null)
                            continue;
                        string rootLabel = ReferenceEquals(root, character) ? "character" : "statsRoot";

                        foreach (var n in CurrentManaCandidates)
                            DumpNumericProbe(root, rootLabel, n);

                        foreach (var n in BurntManaCandidates)
                            DumpNumericProbe(root, rootLabel, n);

                        // RageManaDrain sanity: dump which mana candidates are writable in this build.
                        // This tells us which candidates are actually writable in this game build.
                        DumpCandidateWritableNumeric(root, rootLabel + ".currentMana", CurrentManaCandidates, _ => true);
                        DumpCandidateWritableNumeric(root, rootLabel + ".burntMana", BurntManaCandidates, _ => true);
                    }

                    // 6) Passive buffs: MoveSpeed / StaminaRegen / Health
                    object passiveStats = statsRoot ?? character;
                    string passiveStatsLabel = statsRoot == null ? "character" : "statsRoot";
                    ModLog.LogInfo(
                        $"[MeleeBuff][ReflectionDump][passiveStats] using={passiveStatsLabel} type={passiveStats.GetType().FullName}");

                    DumpCandidateWritableNumeric(passiveStats, "MoveSpeed", MoveSpeedCandidates, v => v > 0.001f);
                    DumpCandidateWritableNumeric(passiveStats, "StaminaRegen", StaminaRegenCandidates, v => v >= 0f);

                    // If statsRoot is null, roots==character only; if statsRoot exists, actual TryFind... also checks character separately.
                    if (!ReferenceEquals(passiveStats, character))
                    {
                        DumpCandidateWritableNumeric(character, "MoveSpeed", MoveSpeedCandidates, v => v > 0.001f);
                        DumpCandidateWritableNumeric(character, "StaminaRegen", StaminaRegenCandidates, v => v >= 0f);
                    }

                    // Rage/Passive writes current HP; dump writable candidates so we can remove curMember guesswork.
                    DumpCandidateWritableNumeric(passiveStats, "healthCur", CurHealthCandidates, v => v >= 0f);
                    foreach (var n in MaxHealthCandidates)
                        DumpNumericProbe(passiveStats, "healthStats", n);

                    DumpOneNumericMethodOverloads(character, HealMethodCandidates);

                    DumpMethodOverloads(character, "SetMana", new[] { typeof(float), typeof(int) });

                    ModLog.LogInfo("[MeleeBuff][ReflectionDump][end]");
                }
                catch (Exception ex)
                {
                    ModLog.LogError($"[MeleeBuff][ReflectionDump][error] {ex.GetType().Name}: {ex.Message}");
                }
            }

            private static bool TryHasMember(object instance, string memberName, BindingFlags flags, out Type memberType)
            {
                memberType = null;
                if (instance == null || string.IsNullOrWhiteSpace(memberName))
                    return false;

                var type = instance.GetType();
                var prop = type.GetProperty(memberName, flags);
                if (prop != null)
                {
                    memberType = prop.PropertyType;
                    return true;
                }

                var field = type.GetField(memberName, flags);
                if (field != null)
                {
                    memberType = field.FieldType;
                    return true;
                }

                return false;
            }

            private static void DumpMethodOverloads(object instance, string methodName, Type[] desiredParamTypes)
            {
                if (instance == null)
                    return;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var type = instance.GetType();
                var methods = type.GetMethods(flags)
                    .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    .ToArray();

                ModLog.LogInfo(
                    $"[MeleeBuff][ReflectionDump][method] {type.FullName}.{methodName} overloads={methods.Length}");

                if (methods.Length == 0)
                    return;

                foreach (var m in methods)
                {
                    var ps = m.GetParameters();
                    string paramSig = string.Join(",", ps.Select(p => p.ParameterType.FullName));
                    bool matchesDesired = desiredParamTypes == null || ps.Length == 1 && desiredParamTypes.Contains(ps[0].ParameterType);
                    ModLog.LogInfo(
                        $"[MeleeBuff][ReflectionDump][method]   overload params=[{paramSig}] matchesDesired={matchesDesired}");
                }
            }

            private static void DumpMethodOverloadsOnType(Type type, string methodName, Type[] desiredParamTypes)
            {
                if (type == null)
                    return;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var methods = type.GetMethods(flags)
                    .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    .ToArray();

                ModLog.LogInfo(
                    $"[MeleeBuff][ReflectionDump][methodOnType] {type.FullName}.{methodName} overloads={methods.Length}");

                if (methods.Length == 0)
                    return;

                foreach (var m in methods)
                {
                    var ps = m.GetParameters();
                    string paramSig = string.Join(",", ps.Select(p => p.ParameterType.FullName));
                    bool matchesDesired = desiredParamTypes == null || ps.Length == 1 && desiredParamTypes.Contains(ps[0].ParameterType);
                    ModLog.LogInfo(
                        $"[MeleeBuff][ReflectionDump][methodOnType]   overload params=[{paramSig}] matchesDesired={matchesDesired}");
                }
            }

            private static void DumpOneNumericMethodOverloads(object instance, string[] methodNames)
            {
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var type = instance?.GetType();
                if (type == null)
                    return;

                foreach (var name in methodNames)
                {
                    var methods = type.GetMethods(flags).Where(m => string.Equals(m.Name, name, StringComparison.Ordinal)).ToArray();
                    if (methods.Length == 0)
                    {
                        ModLog.LogInfo($"[MeleeBuff][ReflectionDump][healMethod] {name} NOTFOUND");
                        continue;
                    }

                    ModLog.LogInfo($"[MeleeBuff][ReflectionDump][healMethod] {name} overloads={methods.Length}");
                    foreach (var m in methods)
                    {
                        var ps = m.GetParameters();
                        string paramSig = string.Join(",", ps.Select(p => p.ParameterType.FullName));
                        ModLog.LogInfo($"[MeleeBuff][ReflectionDump][healMethod]   params=[{paramSig}]");
                    }
                }
            }

            private static void DumpCandidateWritableNumeric(object root, string label, string[] candidates, Func<float, bool> accept)
            {
                if (root == null)
                    return;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var type = root.GetType();

                bool any = false;
                foreach (var n in candidates)
                {
                    if (!TryReadMemberValue(root, n, out var raw, out var memberType, out var isProp, out var err))
                        continue;

                    if (TryConvertNumeric(raw, out var f) && accept(f))
                    {
                        any = true;
                        bool canWrite = false;
                        if (isProp)
                        {
                            var p = type.GetProperty(n, flags);
                            canWrite = p != null && p.CanWrite;
                        }
                        else
                        {
                            var fi = type.GetField(n, flags);
                            canWrite = fi != null && !fi.IsInitOnly;
                        }

                        ModLog.LogInfo(
                            $"[MeleeBuff][ReflectionDump][{label}] found rootType={type.FullName} member={n} memberType={memberType?.FullName ?? "null"} value={f} canWrite={canWrite} err={(err ?? "none")}");
                    }
                }

                if (!any)
                    ModLog.LogInfo($"[MeleeBuff][ReflectionDump][{label}] no writable numeric member met acceptance thresholds on type={type.FullName}");
            }

            private static void DumpNumericProbe(object root, string rootLabel, string memberName)
            {
                if (root == null)
                    return;

                if (!TryReadMemberValue(root, memberName, out var raw, out var memberType, out _, out var err))
                {
                    ModLog.LogInfo($"[MeleeBuff][ReflectionDump][numericProbe] root={rootLabel} member={memberName} NOTFOUND");
                    return;
                }

                if (TryConvertNumeric(raw, out var f))
                {
                    ModLog.LogInfo($"[MeleeBuff][ReflectionDump][numericProbe] root={rootLabel} member={memberName} value={f} memberType={memberType?.FullName ?? "null"} err={(err ?? "none")}");
                }
                else
                {
                    ModLog.LogInfo($"[MeleeBuff][ReflectionDump][numericProbe] root={rootLabel} member={memberName} valueType={raw?.GetType().FullName ?? "null"} memberType={memberType?.FullName ?? "null"} err={(err ?? "none")}");
                }
            }

            private static bool TryConvertNumeric(object raw, out float value)
            {
                value = 0f;
                if (raw == null)
                    return false;

                if (raw is float f) { value = f; return true; }
                if (raw is double d) { value = (float)d; return true; }
                if (raw is int i) { value = i; return true; }
                if (raw is uint ui) { value = ui; return true; }
                if (raw is long l) { value = l; return true; }
                if (raw is ulong ul) { value = ul > (ulong)int.MaxValue ? float.MaxValue : (float)ul; return true; }
                if (raw is short s) { value = s; return true; }
                if (raw is ushort us) { value = us; return true; }
                if (raw is byte b) { value = b; return true; }
                if (raw is sbyte sb) { value = sb; return true; }
                if (raw is decimal m) { value = (float)m; return true; }

                if (raw is string str)
                    return float.TryParse(
                        str,
                        System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture,
                        out value);

                return false;
            }

            private static bool TryReadMemberValue(object instance, string memberName, out object value, out Type memberType, out bool isProperty, out string error)
            {
                value = null;
                memberType = null;
                isProperty = false;
                error = null;

                if (instance == null || string.IsNullOrWhiteSpace(memberName))
                    return false;

                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var type = instance.GetType();

                var prop = type.GetProperty(memberName, flags);
                if (prop != null)
                {
                    isProperty = true;
                    memberType = prop.PropertyType;
                    if (!prop.CanRead)
                    {
                        error = "property !CanRead";
                        return true;
                    }
                    try
                    {
                        value = prop.GetValue(instance, null);
                    }
                    catch (Exception ex)
                    {
                        error = ex.GetType().Name + ":" + ex.Message;
                    }
                    return true;
                }

                var field = type.GetField(memberName, flags);
                if (field != null)
                {
                    isProperty = false;
                    memberType = field.FieldType;
                    try
                    {
                        value = field.GetValue(instance);
                    }
                    catch (Exception ex)
                    {
                        error = ex.GetType().Name + ":" + ex.Message;
                    }
                    return true;
                }

                return false;
            }

            private static string FormatValue(object value)
            {
                if (value == null)
                    return "null";

                try
                {
                    if (value is float f)
                        return f.ToString(System.Globalization.CultureInfo.InvariantCulture);
                    if (value is double d)
                        return d.ToString(System.Globalization.CultureInfo.InvariantCulture);

                    if (value is string s)
                    {
                        if (s.Length > 120)
                            s = s.Substring(0, 120) + "...";
                        return "\"" + s + "\"";
                    }

                    if (value.GetType().IsEnum)
                        return value.ToString();

                    return value.ToString();
                }
                catch
                {
                    return value.GetType().FullName;
                }
            }
        }

        private static class ReflectionUtils
        {
            public static object GetMemberValue(object instance, string memberName)
            {
                if (instance == null || string.IsNullOrWhiteSpace(memberName))
                    return null;

                var type = instance.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var prop = type.GetProperty(memberName, flags);
                if (prop != null)
                {
                    if (!prop.CanRead)
                        return null;
                    if (prop.GetIndexParameters().Length != 0)
                        return null;
                    return prop.GetValue(instance, null);
                }

                var field = type.GetField(memberName, flags);
                if (field != null)
                {
                    return field.GetValue(instance);
                }

                return null;
            }

            public static bool SetMemberValue(object instance, string memberName, object value)
            {
                if (instance == null || string.IsNullOrWhiteSpace(memberName))
                    return false;

                var type = instance.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

                var prop = type.GetProperty(memberName, flags);
                if (prop != null && prop.CanWrite)
                {
                    if (prop.GetIndexParameters().Length != 0)
                        return false;
                    prop.SetValue(instance, value, null);
                    return true;
                }

                var field = type.GetField(memberName, flags);
                if (field != null)
                {
                    if (field.IsInitOnly)
                        return false;
                    field.SetValue(instance, value);
                    return true;
                }

                return false;
            }

            /// <summary>Invokes first matching instance method with one float/double/int parameter.</summary>
            public static bool TryInvokeMethodWithOneNumericArg(object instance, string methodName, float amount)
            {
                if (instance == null || string.IsNullOrWhiteSpace(methodName))
                    return false;

                var type = instance.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                foreach (var method in type.GetMethods(flags))
                {
                    if (!string.Equals(method.Name, methodName, StringComparison.Ordinal))
                        continue;
                    var ps = method.GetParameters();
                    if (ps.Length != 1)
                        continue;
                    var pt = ps[0].ParameterType;
                    if (pt == typeof(float))
                    {
                        method.Invoke(instance, new object[] { amount });
                        return true;
                    }

                    if (pt == typeof(double))
                    {
                        method.Invoke(instance, new object[] { (double)amount });
                        return true;
                    }

                    if (pt == typeof(int))
                    {
                        method.Invoke(instance, new object[] { (int)amount });
                        return true;
                    }
                }

                return false;
            }

            public static object InvokeMethod(object instance, string methodName)
            {
                if (instance == null || string.IsNullOrWhiteSpace(methodName))
                    return null;

                var type = instance.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var method = type.GetMethod(methodName, flags, null, Type.EmptyTypes, null);
                if (method == null)
                    return null;

                return method.Invoke(instance, null);
            }

            public static object InvokeMethodWithArgs(object instance, string methodName, params object[] args)
            {
                if (instance == null || string.IsNullOrWhiteSpace(methodName))
                    return null;

                var type = instance.GetType();
                const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
                var methods = type.GetMethods(flags)
                    .Where(m => string.Equals(m.Name, methodName, StringComparison.Ordinal))
                    .ToArray();

                foreach (var method in methods)
                {
                    var parameters = method.GetParameters();
                    if (parameters.Length != (args?.Length ?? 0))
                        continue;

                    // Deterministic overload match: prefer a method whose parameter types can accept the provided args.
                    if (TryBuildArgumentsForMethod(parameters, args, out var converted))
                        return method.Invoke(instance, converted);
                }

                return null;
            }

            private static bool TryBuildArgumentsForMethod(ParameterInfo[] parameters, object[] args, out object[] convertedArgs)
            {
                convertedArgs = null;
                if (args == null)
                    args = Array.Empty<object>();

                object[] tmp = new object[parameters.Length];
                for (int i = 0; i < parameters.Length; i++)
                {
                    object arg = args[i];
                    Type pt = parameters[i].ParameterType;

                    if (arg == null)
                    {
                        if (pt.IsValueType && Nullable.GetUnderlyingType(pt) == null)
                            return false;
                        tmp[i] = null;
                        continue;
                    }

                    Type at = arg.GetType();
                    if (pt.IsAssignableFrom(at))
                    {
                        tmp[i] = arg;
                        continue;
                    }

                    // Common numeric conversions used by this plugin.
                    if (pt == typeof(float))
                    {
                        if (arg is float f) { tmp[i] = f; continue; }
                        if (arg is double d) { tmp[i] = (float)d; continue; }
                        if (arg is int ii) { tmp[i] = ii; continue; }
                        if (arg is long ll) { tmp[i] = ll; continue; }
                    }

                    if (pt == typeof(double))
                    {
                        if (arg is double d) { tmp[i] = d; continue; }
                        if (arg is float f) { tmp[i] = (double)f; continue; }
                        if (arg is int ii) { tmp[i] = ii; continue; }
                        if (arg is long ll) { tmp[i] = (double)ll; continue; }
                    }

                    if (pt == typeof(int))
                    {
                        if (arg is int ii) { tmp[i] = ii; continue; }
                        if (arg is float f) { tmp[i] = (int)f; continue; }
                        if (arg is double d) { tmp[i] = (int)d; continue; }
                        if (arg is long ll) { tmp[i] = (int)ll; continue; }
                    }

                    return false;
                }

                convertedArgs = tmp;
                return true;
            }
        }
    }
}
