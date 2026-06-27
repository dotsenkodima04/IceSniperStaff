using System;
using System.Collections.Generic;
using System.Reflection;
using BepInEx;
using BepInEx.Bootstrap;
using BepInEx.Configuration;
using BepInEx.Logging;
using HarmonyLib;
using Jotunn.Configs;
using Jotunn.Entities;
using Jotunn.Managers;
using Jotunn.Utils;
using UnityEngine;

namespace SniperStaff
{
    // ============================================================================
    //  Rune Sniper Staff
    //
    //  Crossbow-style magic staff: draws like an arbalest, fires a single fast ice
    //  bolt in a flat line. Cloned from the vanilla frost projectile
    //  (staff_iceshard_projectile) so it is already cold/blue with a frost trail.
    //
    //  Sound: the FIRE sound stays vanilla. The RELOAD sound is a custom 1s clip
    //  ("reload_sfx" in the asset bundle) played during the LAST second of the
    //  reload, and cut short if the reload is interrupted (see ReloadSoundPatch).
    //
    //  Two balance/recipe modes, chosen ONCE at registration:
    //    * Wizardry installed  -> WizardTable_TW recipe + "Sniper" baseline stats.
    //    * Wizardry absent      -> Galdr Table (piece_magetable) recipe in the spirit
    //                              of the vanilla Staff of Frost, + "Sniper.NoWizardry"
    //                              stats (~+35% over baseline, faster reload).
    //  See the CHANGELOG block at the bottom of this file for the full v1.0.0 diff.
    // ============================================================================

    [BepInPlugin(PluginGUID, PluginName, PluginVersion)]
    [BepInDependency(Jotunn.Main.ModGuid)]
    [BepInDependency(WizardryGUID, BepInDependency.DependencyFlags.SoftDependency)]
    public class SniperStaffPlugin : BaseUnityPlugin
    {
        public const string PluginGUID = "dots.icesniperstaff";
        // therzieMods Wizardry — soft dependency; recipe uses its prefabs when present.
        public const string WizardryGUID = "Therzie.Wizardry";
        public const string PluginName = "Ice Sniper Staff";
        public const string PluginVersion = "1.0.0";

        internal static ManualLogSource Log;
        private readonly Harmony _harmony = new Harmony(PluginGUID);

        internal const string NewPrefab = "RuneStaffSniper";

        // ---- the vanilla weapon we inherit combat behaviour from ----
        internal const string VanillaReference = "CrossbowArbalest";

        private const string BundleResource = "SniperStaff.Assets.bundles.sniperstaff";
        private const string BundleName = "sniperstaff";

        // Our own cloned projectile prefab name.
        internal const string CustomProjectile = "RuneStaffSniper_projectile";

        // Custom reload sound clip name inside the asset bundle (file: reload_sfx.wav).
        private const string ReloadClipName = "reload_sfx";

        // Custom icon sprite name inside the asset bundle (file: icon_sniper.png,
        // Texture Type = Sprite). Change this if you name the PNG differently.
        private const string IconName = "icon_icestaff";

        // Cached projectile prefab that the staff will actually fire. Resolved at
        // world load (warmup) and lazily on first fire, NOT at registration.
        internal static GameObject StaffProjectile;

        // Custom reload audio clip, loaded from the bundle at registration.
        internal static AudioClip ReloadClip;

        // Resolved ONCE at registration: is therzieMods Wizardry installed?
        // Drives both the recipe branch and which stat set is read (see Eff* below).
        private static bool _wizardry;

        // Candidate projectile prefabs, in priority order. Our custom one comes first;
        // the rest are fallbacks in case cloning failed.
        private static readonly string[] ProjectileCandidates =
        {
            CustomProjectile,              // our ice sniper bolt
            "staff_iceshard_projectile",  // vanilla frost projectile (confirmed)
            "staff_fireball_projectile",  // last-resort visual fallback
        };

        // Base prefabs we try to clone the custom projectile from, in order.
        private static readonly string[] ProjectileBaseCandidates =
        {
            "staff_iceshard_projectile",   // confirmed present in this game version
            "DvergerStaffIce_projectile",  // alt frost projectile (dverger)
            "staff_fireball_projectile",   // last-resort fallback so the staff still fires
        };

        // ---- shared tuning (also used as the Wizardry-mode baseline) ----
        internal static ConfigEntry<float> Damage;
        internal static ConfigEntry<float> PierceDamage;
        internal static ConfigEntry<float> FrostDamage;
        internal static ConfigEntry<float> PierceDamagePerLevel;
        internal static ConfigEntry<float> FrostDamagePerLevel;
        internal static ConfigEntry<float> Velocity;
        internal static ConfigEntry<float> Accuracy;
        internal static ConfigEntry<float> EitrCost;
        internal static ConfigEntry<float> ReloadTime;
        internal static ConfigEntry<float> ReloadVolume;
        internal static ConfigEntry<bool> SilenceReloadAnim;
        internal static ConfigEntry<bool> FlatShot;
        internal static ConfigEntry<bool> NoExplosion;
        internal static ConfigEntry<float> ProjectileScale;

        // ---- NoWizardry overrides: used ONLY when Wizardry is absent ----
        internal static ConfigEntry<float> NW_PierceDamage;
        internal static ConfigEntry<float> NW_FrostDamage;
        internal static ConfigEntry<float> NW_PierceDamagePerLevel;
        internal static ConfigEntry<float> NW_FrostDamagePerLevel;
        internal static ConfigEntry<float> NW_Velocity;
        internal static ConfigEntry<float> NW_EitrCost;
        internal static ConfigEntry<float> NW_ReloadTime;

        private static readonly Dictionary<string, Color> MaterialColors = new Dictionary<string, Color>
        {
            { "Mat_Wood",    new Color(0.45f, 0.30f, 0.16f, 1f) },
            { "Mat_Metal",   new Color(0.55f, 0.57f, 0.60f, 1f) },
            // Mat_Crystal intentionally NOT here — its color/emission is authored in
            // the Unity prefab and preserved (see PreserveMaterials below).
        };

        // Materials whose color/emission must NOT be overwritten by code, so that
        // edits made in the Unity prefab survive. Shader is still repaired.
        private static readonly HashSet<string> PreserveMaterials = new HashSet<string>
        {
            "Mat_Crystal",
        };

        private AssetBundle _bundle;

        private void Awake()
        {
            Log = Logger;
            BindConfig();
            PrefabManager.OnVanillaPrefabsAvailable += RegisterStaff;
            _harmony.PatchAll();
            Log.LogInfo(PluginName + " v" + PluginVersion + " loaded.");
        }

        private void OnDestroy()
        {
            if (_harmony != null) _harmony.UnpatchSelf();
            if (_bundle != null) _bundle.Unload(false);
        }

        private void BindConfig()
        {
            // ---- shared / Wizardry-mode baseline ----
            Damage = Config.Bind("Sniper", "DamageMultiplier", 1f, "Damage multiplier applied at fire time (1 = use raw values below).");
            PierceDamage = Config.Bind("Sniper", "PierceDamage", 70f, "Pierce damage per shot (quality 1).");
            FrostDamage = Config.Bind("Sniper", "FrostDamage", 170f, "Frost damage per shot (quality 1).");
            PierceDamagePerLevel = Config.Bind("Sniper", "PierceDamagePerLevel", 10f, "Extra pierce damage gained per upgrade level.");
            FrostDamagePerLevel = Config.Bind("Sniper", "FrostDamagePerLevel", 15f, "Extra frost damage gained per upgrade level.");
            Velocity = Config.Bind("Sniper", "Velocity", 240f, "Projectile speed at fire time (sniper = fast).");
            Accuracy = Config.Bind("Sniper", "Accuracy", 0f, "Aim spread in degrees.");
            EitrCost = Config.Bind("Sniper", "EitrCost", 40f, "Eitr cost per shot.");
            ReloadTime = Config.Bind("Sniper", "ReloadTime", 2f, "Crossbow-style reload/draw time in seconds.");
            ReloadVolume = Config.Bind("Sniper", "ReloadVolume", 1f, "Reload sound volume (0 = silent, 1 = full).");
            SilenceReloadAnim = Config.Bind("Sniper", "SilenceReloadAnim", true, "Clear the reload animation to silence the vanilla crossbow reload sound. May also remove the visible reload animation.");
            FlatShot = Config.Bind("Sniper", "FlatShot", true, "Remove projectile gravity for a flat line.");
            NoExplosion = Config.Bind("Sniper", "NoExplosion", true, "Strip the AoE so it's a clean single-target dart.");
            ProjectileScale = Config.Bind("Sniper", "ProjectileScale", 1.4f, "Visual size multiplier for the projectile (1 = vanilla).");

            // ---- Standalone (no Wizardry) tuning: ~+35% over the Wizardry baseline. ----
            // These are read INSTEAD OF the "Sniper" values above when Wizardry is NOT
            // installed. Accuracy and DamageMultiplier are shared across both modes and
            // are intentionally NOT duplicated here.
            NW_PierceDamage = Config.Bind("Sniper.NoWizardry", "PierceDamage", 95f, "Pierce damage per shot (quality 1) when Wizardry is absent.");
            NW_FrostDamage = Config.Bind("Sniper.NoWizardry", "FrostDamage", 230f, "Frost damage per shot (quality 1) when Wizardry is absent.");
            NW_PierceDamagePerLevel = Config.Bind("Sniper.NoWizardry", "PierceDamagePerLevel", 14f, "Extra pierce per upgrade level when Wizardry is absent.");
            NW_FrostDamagePerLevel = Config.Bind("Sniper.NoWizardry", "FrostDamagePerLevel", 20f, "Extra frost per upgrade level when Wizardry is absent.");
            NW_Velocity = Config.Bind("Sniper.NoWizardry", "Velocity", 300f, "Projectile speed when Wizardry is absent.");
            NW_EitrCost = Config.Bind("Sniper.NoWizardry", "EitrCost", 40f, "Eitr cost per shot when Wizardry is absent.");
            NW_ReloadTime = Config.Bind("Sniper.NoWizardry", "ReloadTime", 1.7f, "Reload time when Wizardry is absent (lower = faster).");
        }

        // ---- Effective stat accessors --------------------------------------------
        // Pick the NoWizardry override when Wizardry is absent, else the baseline.
        // _wizardry is set in RegisterStaff before any of these are read.
        private static float EffPierce => _wizardry ? PierceDamage.Value : NW_PierceDamage.Value;
        private static float EffFrost => _wizardry ? FrostDamage.Value : NW_FrostDamage.Value;
        private static float EffPiercePerLvl => _wizardry ? PierceDamagePerLevel.Value : NW_PierceDamagePerLevel.Value;
        private static float EffFrostPerLvl => _wizardry ? FrostDamagePerLevel.Value : NW_FrostDamagePerLevel.Value;
        private static float EffEitr => _wizardry ? EitrCost.Value : NW_EitrCost.Value;
        private static float EffReload => _wizardry ? ReloadTime.Value : NW_ReloadTime.Value;
        // internal: read by AttackFirePatch at fire time.
        internal static float EffVelocity => _wizardry ? Velocity.Value : NW_Velocity.Value;

        private void RegisterStaff()
        {
            try
            {
                // Decide the mode ONCE, before recipe/stat setup reads it.
                _wizardry = Chainloader.PluginInfos.ContainsKey(WizardryGUID);
                Log.LogInfo("Wizardry detected: " + _wizardry +
                            " (mode: " + (_wizardry ? "Wizardry baseline" : "standalone / Galdr Table, buffed") + ").");

                _bundle = AssetUtils.LoadAssetBundleFromResources(BundleName, Assembly.GetExecutingAssembly());
                if (_bundle == null)
                {
                    Log.LogError("AssetBundle '" + BundleName + "' not found as embedded resource '" + BundleResource + "'.");
                    return;
                }

                GameObject prefab = _bundle.LoadAsset<GameObject>(NewPrefab);
                if (prefab == null)
                {
                    Log.LogError("Prefab '" + NewPrefab + "' not found inside bundle '" + BundleName + "'.");
                    return;
                }

                // ---- load the custom reload sound clip from the bundle ----
                ReloadClip = _bundle.LoadAsset<AudioClip>(ReloadClipName);
                if (ReloadClip == null)
                    Log.LogError("Reload clip '" + ReloadClipName + "' NOT found in bundle '" + BundleName + "'. " +
                                 "Check the AssetBundle assignment in Unity and the clip name.");
                else
                    Log.LogInfo("Reload clip '" + ReloadClipName + "' loaded, length=" + ReloadClip.length + "s.");

                // ---- shader diagnostics ----
                Shader gameStandard = Shader.Find("Standard");
                Log.LogDebug("Game Shader.Find(\"Standard\") = " +
                    (gameStandard == null ? "NULL" : gameStandard.name + " supported=" + gameStandard.isSupported));

                // ---- grab the vanilla CROSSBOW as our reference ----
                GameObject vanilla = PrefabManager.Instance.GetPrefab(VanillaReference);
                if (vanilla == null)
                    Log.LogError("Vanilla reference '" + VanillaReference + "' not found! " +
                                 "Check the exact prefab name in LogOutput.log.");

                var vmat = vanilla != null ? vanilla.GetComponentInChildren<MeshRenderer>(true) : null;
                Shader vanillaShader = vmat != null && vmat.sharedMaterial != null ? vmat.sharedMaterial.shader : null;
                Log.LogDebug("Vanilla mesh shader = " +
                    (vanillaShader == null ? "NULL" : vanillaShader.name + " supported=" + vanillaShader.isSupported));

                // ---- repair bundle materials + apply colors ----
                FixMaterials(prefab, gameStandard, vanillaShader);

                // ---- recipe + combat data ----
                ItemConfig itemConfig = BuildRecipe();
                ConfigureWeapon(prefab, vanilla);

                // ---- icon: prefer the custom sprite from the bundle; fall back to a
                //      rendered icon if it isn't found. ----
                Sprite icon = _bundle.LoadAsset<Sprite>(IconName);
                if (icon != null)
                {
                    Log.LogInfo("Custom icon '" + IconName + "' loaded from bundle.");
                }
                else
                {
                    Log.LogWarning("Custom icon '" + IconName + "' NOT found in bundle; rendering a fallback. " +
                                   "Check the sprite's Texture Type = Sprite and its AssetBundle assignment in Unity.");
                    icon = RenderManager.Instance.Render(prefab, RenderManager.IsometricRotation);
                }
                if (icon != null) itemConfig.Icon = icon;
                else Log.LogWarning("No icon available (bundle sprite missing and render returned null).");

                // ---- register ----
                ItemManager.Instance.AddItem(new CustomItem(prefab, fixReference: true, itemConfig));

                AddLocalization();

                Log.LogInfo("Registered " + NewPrefab + " from bundle.");
            }
            catch (Exception e)
            {
                Log.LogError("RegisterStaff failed: " + e);
            }
            finally
            {
                PrefabManager.OnVanillaPrefabsAvailable -= RegisterStaff;
            }
        }

        // Builds the crafting recipe.
        //   * Wizardry installed -> WizardTable_TW station + therzieMods materials.
        //   * Wizardry absent     -> Galdr Table (piece_magetable), in the spirit of
        //                            the vanilla Staff of Frost (StaffIceShards).
        // Reads the cached _wizardry flag (set in RegisterStaff), NOT a local lookup.
        private static ItemConfig BuildRecipe()
        {
            RequirementConfig[] reqs;
            string station;
            int stationLevel;

            if (_wizardry)
            {
                station = "WizardTable_TW";
                stationLevel = 4;
                reqs = new[]
                {
                    new RequirementConfig { Item = "EnchantedWoodMountain_TW", Amount = 20, AmountPerLevel = 0, Recover = true },
                    new RequirementConfig { Item = "Staffcore_Mountain_TW",    Amount =  3, AmountPerLevel = 0, Recover = true },
                    new RequirementConfig { Item = "Silver",                   Amount =  5, AmountPerLevel = 0, Recover = true },
                    new RequirementConfig { Item = "ArcaneScroll_Mountain_TW", Amount =  0, AmountPerLevel = 2, Recover = false },
                };
                Log.LogDebug("Recipe: Wizardry detected -> WizardTable_TW lvl 4, scroll upgrades.");
            }
            else
            {
                // Galdr Table, in the spirit of the vanilla Staff of Frost (StaffIceShards),
                // but tuned for the buffed standalone version.
                // NOTE: verify these prefab names against LogOutput.log for your build.
                //   station "piece_magetable" = Galdr Table.
                //   "Eitr" is the Refined Eitr item id (Mistlands).
                station = "piece_magetable";
                stationLevel = 1;
                reqs = new[]
                {
                    new RequirementConfig { Item = "YggdrasilWood", Amount = 10, AmountPerLevel = 5, Recover = true },
                    new RequirementConfig { Item = "FreezeGland",   Amount =  6, AmountPerLevel = 3, Recover = true },
                    new RequirementConfig { Item = "Eitr",          Amount = 12, AmountPerLevel = 5, Recover = true }, // Refined Eitr
                    new RequirementConfig { Item = "Iron",          Amount =  4, AmountPerLevel = 2, Recover = true },
                };
                Log.LogWarning("Recipe: Wizardry NOT installed -> Galdr Table (piece_magetable) lvl 1, frost-staff recipe.");
            }

            return new ItemConfig
            {
                Name = "$item_runestaff_sniper",
                Description = "$item_runestaff_sniper_desc",
                CraftingStation = station,
                MinStationLevel = stationLevel,
                Requirements = reqs
            };
        }

        // Copies crossbow combat behaviour from CrossbowArbalest onto our staff and
        // applies the sniper-specific tuning (single fast ice bolt, eitr cost, no ammo).
        // Stats are read via the Eff* accessors so the NoWizardry override set is used
        // automatically when Wizardry is absent.
        private void ConfigureWeapon(GameObject prefab, GameObject vanilla)
        {
            ItemDrop drop = prefab.GetComponent<ItemDrop>();
            if (drop == null || vanilla == null)
            {
                Log.LogWarning("Could not copy weapon data: drop=" + (drop != null) + " vanilla=" + (vanilla != null));
                return;
            }

            var vShared = vanilla.GetComponent<ItemDrop>().m_itemData.m_shared;
            var shared = drop.m_itemData.m_shared;

            // --- core identity that drives ANIMATION & GRIP & SKILL ---
            shared.m_itemType = vShared.m_itemType;             // Bow (crossbows use the Bow item type)
            shared.m_animationState = vShared.m_animationState;  // Crossbow grip/hold (KEEP -> arbalest animation)
            shared.m_attack = vShared.m_attack.Clone();         // carries m_attackAnimation = "crossbow_fire"
            shared.m_secondaryAttack = vShared.m_secondaryAttack.Clone();

            // SKILL: use Elemental Magic (not Crossbows) so hits level Elemental magic
            // and damage scales off it. Animation is driven by m_animationState above,
            // NOT by skillType, so the crossbow look stays.
            shared.m_skillType = Skills.SkillType.ElementalMagic;

            // RELOAD: set our configured reload time directly. m_reloadTime is a public
            // field on Attack; the game reads it via GetWeaponLoadingTime().
            shared.m_attack.m_reloadTime = EffReload;
            shared.m_attack.m_reloadStaminaDrain = 0f;
            shared.m_attack.m_reloadEitrDrain = 0f; // eitr is spent on the shot, not on reload

            // The vanilla crossbow reload sound is tied to the reload animation state.
            // Clearing the reload animation name silences it (also removes the visible
            // reload animation). Toggleable via config.
            Log.LogDebug("Reload animation (original) = '" + shared.m_attack.m_reloadAnimation + "'");
            if (SilenceReloadAnim.Value)
            {
                shared.m_attack.m_reloadAnimation = "";
                Log.LogDebug("SilenceReloadAnim: cleared m_reloadAnimation.");
            }

            // --- DAMAGE: explicit pierce + frost per shot (no other types) ---
            var dmg = vShared.m_damages;
            dmg.m_damage = 0f;
            dmg.m_blunt = 0f;
            dmg.m_slash = 0f;
            dmg.m_pierce = EffPierce;
            dmg.m_chop = 0f;
            dmg.m_pickaxe = 0f;
            dmg.m_fire = 0f;
            dmg.m_frost = EffFrost;
            dmg.m_lightning = 0f;
            dmg.m_poison = 0f;
            dmg.m_spirit = 0f;
            shared.m_damages = dmg;

            // --- PER-LEVEL GROWTH (makes upgrading to quality 4 worthwhile) ---
            var dmgPerLvl = vShared.m_damagesPerLevel;
            dmgPerLvl.m_damage = 0f;
            dmgPerLvl.m_blunt = 0f;
            dmgPerLvl.m_slash = 0f;
            dmgPerLvl.m_pierce = EffPiercePerLvl;
            dmgPerLvl.m_chop = 0f;
            dmgPerLvl.m_pickaxe = 0f;
            dmgPerLvl.m_fire = 0f;
            dmgPerLvl.m_frost = EffFrostPerLvl;
            dmgPerLvl.m_lightning = 0f;
            dmgPerLvl.m_poison = 0f;
            dmgPerLvl.m_spirit = 0f;
            shared.m_damagesPerLevel = dmgPerLvl;

            shared.m_attackForce = vShared.m_attackForce;
            shared.m_useDurability = vShared.m_useDurability;
            shared.m_maxDurability = vShared.m_maxDurability;
            shared.m_destroyBroken = vShared.m_destroyBroken;
            shared.m_equipDuration = vShared.m_equipDuration;
            shared.m_aiAttackRange = vShared.m_aiAttackRange;

            // --- AMMO: remove the bolt requirement; charge Eitr instead ---
            shared.m_ammoType = "";                              // game no longer looks for a bolt item
            shared.m_attack.m_attackEitr = EffEitr;              // vanilla Attack spends this & blocks shot if too low
            shared.m_attack.m_attackStamina = 0f;                // magic weapon: no stamina to fire
            shared.m_attack.m_drawStaminaDrain = 0f;             // and no stamina while "loading"

            // --- PROJECTILE: assigned later, NOT here. ZNetScene prefabs don't exist
            //     at registration, so BuildCustomProjectile/ResolveProjectile run at
            //     world load (EnsureProjectileReady, on the loading screen) and lazily
            //     on the first shot (AttackFirePatch). Assigning here would only ever
            //     pick a fallback or NULL, so it was removed. ---

            // --- our identity / tuning ---
            shared.m_name = "$item_runestaff_sniper";
            shared.m_description = "$item_runestaff_sniper_desc";
            shared.m_maxQuality = 4;

            // single projectile, no burst (sniper feel)
            shared.m_attack.m_projectiles = 1;
            shared.m_attack.m_projectileBursts = 1;
            shared.m_attack.m_burstInterval = 0f;

            Log.LogDebug("Setup -> attackAnim='" + shared.m_attack.m_attackAnimation +
                        "', skill=" + shared.m_skillType +
                        ", animState=" + shared.m_animationState +
                        ", ammoType='" + shared.m_ammoType + "'" +
                        ", attackEitr=" + shared.m_attack.m_attackEitr +
                        ", reloadTime=" + shared.m_attack.m_reloadTime + ").");
            Log.LogDebug("VERIFY stats (" + (_wizardry ? "Wizardry" : "NoWizardry") + ") -> " +
                        "pierce=" + shared.m_damages.m_pierce +
                        " frost=" + shared.m_damages.m_frost +
                        " | perLevel pierce=" + shared.m_damagesPerLevel.m_pierce +
                        " frost=" + shared.m_damagesPerLevel.m_frost +
                        " | velocity=" + EffVelocity +
                        " | maxQuality=" + shared.m_maxQuality +
                        " (multiplier at fire=" + Damage.Value + ").");
        }

        // ZNetScene-safe projectile setup. Triggered at world load (DungeonDB.Start)
        // so the one-time clone/recolor cost happens on the loading screen, not on the
        // first shot. Idempotent and still callable from fire as a safety net.
        private static bool _projectileReady;

        internal static void EnsureProjectileReady()
        {
            if (_projectileReady) return;
            if (ZNetScene.instance == null) return; // not loaded yet; try again later

            BuildCustomProjectile();      // clone the ice base now that prefabs exist
            StaffProjectile = ResolveProjectile();

            if (StaffProjectile != null && StaffProjectile.name == CustomProjectile)
            {
                _projectileReady = true;
                Log.LogDebug("EnsureProjectileReady: custom projectile is live.");
            }
            else
            {
                Log.LogWarning("EnsureProjectileReady: still using fallback '" +
                               (StaffProjectile != null ? StaffProjectile.name : "NULL") + "'.");
            }

            // Push the resolved projectile into the staff's SHARED attack template now,
            // on the loading screen. Without this, the shared template's projectile is
            // still null when the game copies it into the per-shot Attack on the FIRST
            // shot -> "Object you want to instantiate is null". (AttackFirePatch also
            // sets the per-shot working copy as a belt-and-braces guard.)
            if (StaffProjectile != null)
            {
                GameObject staff = PrefabManager.Instance.GetPrefab(NewPrefab);
                ItemDrop drop = staff != null ? staff.GetComponent<ItemDrop>() : null;
                if (drop != null)
                {
                    drop.m_itemData.m_shared.m_attack.m_attackProjectile = StaffProjectile;
                    Log.LogDebug("EnsureProjectileReady: shared m_attackProjectile set -> " + StaffProjectile.name + ".");
                }
            }

            ApplyFireSound();
        }

        // Sets the staff's FIRE sound and silences the vanilla crossbow reload sound.
        // The sfx prefabs live in ZNetScene, so this runs after world load. Idempotent.
        // (Our custom reload sound is handled separately in ReloadSoundPatch.)
        private static bool _soundsApplied;
        private static readonly string[] FireSfxCandidates =
        {
            "fx_iceshard_launch",   // ice shard launch (preferred)
            "sfx_dverger_ice_projectile_start",
            "sfx_icestaff_start",
        };

        private static void ApplyFireSound()
        {
            if (_soundsApplied) return;

            GameObject staff = PrefabManager.Instance.GetPrefab(NewPrefab);
            if (staff == null) return;
            ItemDrop drop = staff.GetComponent<ItemDrop>();
            if (drop == null) return;

            var shared = drop.m_itemData.m_shared;

            // ---- set our fire sound ----
            GameObject fireSfx = FirstExisting(FireSfxCandidates);
            if (fireSfx != null)
            {
                SetEffect(shared.m_attack.m_startEffect, fireSfx);
                SetEffect(shared.m_attack.m_triggerEffect, fireSfx);
                Log.LogDebug("ApplyFireSound: fire sound -> " + fireSfx.name);
            }
            else
            {
                Log.LogWarning("ApplyFireSound: no fire sfx candidate found; keeping vanilla.");
            }

            _soundsApplied = true;
        }

        private static GameObject FirstExisting(string[] names)
        {
            foreach (string n in names)
            {
                GameObject p = PrefabManager.Instance.GetPrefab(n);
                if (p != null) return p;
            }
            return null;
        }

        // Replaces an EffectList's prefabs with a single effect prefab.
        private static void SetEffect(EffectList list, GameObject prefab)
        {
            if (list == null || prefab == null) return;
            list.m_effectPrefabs = new[]
            {
                new EffectList.EffectData
                {
                    m_prefab = prefab,
                    m_enabled = true,
                    m_variant = -1,
                }
            };
        }

        private static void BuildCustomProjectile()
        {
            if (PrefabManager.Instance.GetPrefab(CustomProjectile) != null)
                return; // already created (e.g. on a relog)

            // Find the best available base projectile (prefer frost/ice).
            GameObject src = null;
            string usedBase = null;
            foreach (string baseName in ProjectileBaseCandidates)
            {
                GameObject candidate = PrefabManager.Instance.GetPrefab(baseName);
                if (candidate != null && candidate.GetComponent<Projectile>() != null)
                {
                    src = candidate;
                    usedBase = baseName;
                    break;
                }
                Log.LogDebug("BuildCustomProjectile: base candidate '" + baseName + "' -> " +
                            (candidate == null ? "not found" : "no Projectile component"));
            }
            if (src == null)
            {
                Log.LogError("BuildCustomProjectile: no usable base projectile found; staff will use fallback.");
                return;
            }
            Log.LogDebug("BuildCustomProjectile: cloning base '" + usedBase + "'.");

            GameObject clone = PrefabManager.Instance.CreateClonedPrefab(CustomProjectile, src);
            if (clone == null)
            {
                Log.LogError("BuildCustomProjectile: CreateClonedPrefab returned null.");
                return;
            }

            // ---- size: scale up the visual a bit (look only) ----
            float s = Mathf.Max(0.1f, ProjectileScale.Value);
            if (Mathf.Abs(s - 1f) > 0.001f)
            {
                foreach (Transform child in clone.transform)
                    child.localScale *= s;
            }

            // ---- physics + behaviour ----
            Projectile proj = clone.GetComponent<Projectile>();
            if (proj != null)
            {
                ApplyProjectilePhysics(proj);

                if (NoExplosion.Value)
                    StripSpawnOnHit(proj);
            }
            else
            {
                Log.LogWarning("BuildCustomProjectile: clone has no Projectile component?!");
            }

            Log.LogDebug("BuildCustomProjectile: created '" + CustomProjectile +
                        "' from base, gravity=" + (proj != null ? proj.m_gravity.ToString() : "n/a") +
                        ", noExplosion=" + NoExplosion.Value);
        }

        // Centralized projectile physics tweaks (gravity / ray radius).
        internal static void ApplyProjectilePhysics(Projectile proj)
        {
            if (proj == null) return;
            if (FlatShot.Value) proj.m_gravity = 0f;
            proj.m_rayRadius = Mathf.Max(proj.m_rayRadius, 0.2f);
        }

        // Nulls/clears any "spawnOnHit"-style fields on a Projectile via reflection,
        // so we don't break compilation if a given game version renames them.
        private static void StripSpawnOnHit(Projectile proj)
        {
            var fields = typeof(Projectile).GetFields(
                BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            foreach (var fi in fields)
            {
                if (fi.Name.IndexOf("spawnOnHit", StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                try
                {
                    if (typeof(GameObject).IsAssignableFrom(fi.FieldType))
                    {
                        fi.SetValue(proj, null);
                    }
                    else if (typeof(System.Collections.IList).IsAssignableFrom(fi.FieldType))
                    {
                        var list = fi.GetValue(proj) as System.Collections.IList;
                        if (list != null) list.Clear();
                    }
                    Log.LogDebug("StripSpawnOnHit: cleared field '" + fi.Name + "'.");
                }
                catch (Exception ex)
                {
                    Log.LogWarning("StripSpawnOnHit: could not clear '" + fi.Name + "': " + ex.Message);
                }
            }
        }

        // Returns the first candidate projectile prefab that PrefabManager actually
        // has (and that carries a Projectile component).
        private static GameObject ResolveProjectile()
        {
            foreach (string name in ProjectileCandidates)
            {
                GameObject p = PrefabManager.Instance.GetPrefab(name);
                if (p != null && p.GetComponent<Projectile>() != null)
                {
                    Log.LogDebug("ResolveProjectile: using '" + name + "'.");
                    return p;
                }
            }
            return null;
        }

        private static void FixMaterials(GameObject root, Shader gameStandard, Shader vanillaShader)
        {
            Shader chosen = null;
            if (gameStandard != null && gameStandard.isSupported) chosen = gameStandard;
            else if (vanillaShader != null && vanillaShader.isSupported) chosen = vanillaShader;
            else chosen = Shader.Find("Custom/Creature");

            if (chosen == null)
            {
                Log.LogError("FixMaterials: no usable shader found; staff will render pink/white.");
                return;
            }

            Log.LogDebug("FixMaterials: using shader '" + chosen.name + "'.");

            int count = 0;
            foreach (Renderer r in root.GetComponentsInChildren<Renderer>(true))
            {
                foreach (Material m in r.sharedMaterials)
                {
                    if (m == null) continue;
                    m.shader = chosen;   // always repair the dead bundle shader

                    if (PreserveMaterials.Contains(m.name))
                    {
                        count++;
                        continue;
                    }

                    Color c;
                    if (!MaterialColors.TryGetValue(m.name, out c))
                        c = new Color(0.7f, 0.7f, 0.7f, 1f);

                    if (m.HasProperty("_Color")) m.SetColor("_Color", c);
                    if (m.HasProperty("_MainColor")) m.SetColor("_MainColor", c);
                    if (m.HasProperty("_Glossiness")) m.SetFloat("_Glossiness", 0.2f);
                    if (m.HasProperty("_Smoothness")) m.SetFloat("_Smoothness", 0.2f);
                    if (m.HasProperty("_Metallic")) m.SetFloat("_Metallic", 0.0f);
                    count++;
                }
            }
            Log.LogDebug("FixMaterials: repaired " + count + " materials (preserved color on: " +
                        string.Join(", ", PreserveMaterials) + ").");
        }

        private void AddLocalization()
        {
            CustomLocalization loc = LocalizationManager.Instance.GetLocalization();

            // To add a language later, add another loc.AddTranslation("<Language>", ...)
            // block with the same keys. Keys are internal and shared across languages.
            loc.AddTranslation("English", new Dictionary<string, string>
            {
                { "item_runestaff_sniper",      "Ice Sniper Staff" },
                { "item_runestaff_sniper_desc", "A focusing rune mounted on a crossbow-stock. Draws like an arbalest, looses a single ice bolt in a dead-straight line. Slow to load, devastating on a hit." },
            });
        }

        internal static bool IsSniperWeapon(ItemDrop.ItemData weapon)
        {
            return weapon != null
                && weapon.m_dropPrefab != null
                && weapon.m_dropPrefab.name == NewPrefab;
        }
    }

    // ---- Patch 0: warm up the custom projectile at world load (loading screen),
    //      so the clone/recolor cost doesn't cause a hitch on the FIRST shot. ----
    [HarmonyPatch(typeof(DungeonDB), "Start")]
    internal static class ProjectileWarmupPatch
    {
        private static void Postfix()
        {
            try { SniperStaffPlugin.EnsureProjectileReady(); }
            catch (Exception e) { SniperStaffPlugin.Log.LogWarning("Warmup failed (will retry on fire): " + e.Message); }
        }
    }

    // ---- Patch 1: sniper velocity/accuracy/damage + flat trajectory at fire time ----
    [HarmonyPatch(typeof(Attack), "FireProjectileBurst")]
    internal static class AttackFirePatch
    {
        private static void Prefix(Attack __instance)
        {
            if (__instance == null || __instance.m_weapon == null) return;
            if (!SniperStaffPlugin.IsSniperWeapon(__instance.m_weapon)) return;

            // Make sure the staff fires OUR projectile. ZNetScene-based projectiles
            // aren't available at registration time, so we (re)resolve lazily here.
            var atk = __instance.m_weapon.m_shared.m_attack;
            if (SniperStaffPlugin.StaffProjectile == null ||
                SniperStaffPlugin.StaffProjectile.name != SniperStaffPlugin.CustomProjectile)
            {
                SniperStaffPlugin.EnsureProjectileReady();
            }
            if (SniperStaffPlugin.StaffProjectile != null)
            {
                // CRITICAL: FireProjectileBurst instantiates __instance.m_attackProjectile
                // (the per-shot working copy on THIS Attack), which the game already
                // copied from the shared template BEFORE this Prefix runs. On the very
                // first shot the shared template's projectile wasn't assigned yet, so the
                // working copy is null -> "Object you want to instantiate is null".
                // Writing BOTH the working copy and the shared template fixes shot #1.
                __instance.m_attackProjectile = SniperStaffPlugin.StaffProjectile;
                atk.m_attackProjectile = SniperStaffPlugin.StaffProjectile;
            }
            else
            {
                // No projectile resolved yet: let vanilla handle it (it will skip the
                // instantiate when null) rather than throwing. Should only happen if
                // ZNetScene isn't ready, which is not the case at fire time.
                SniperStaffPlugin.Log.LogWarning("AttackFirePatch: projectile still null at fire; shot skipped.");
                return;
            }

            // Velocity uses the effective (mode-aware) value; accuracy & multiplier
            // are shared across both modes.
            float vel = SniperStaffPlugin.EffVelocity;
            float acc = SniperStaffPlugin.Accuracy.Value;

            __instance.m_projectileVel = vel;
            __instance.m_projectileVelMin = vel;
            __instance.m_projectileAccuracy = acc;
            __instance.m_projectileAccuracyMin = acc;
            __instance.m_damageMultiplier = SniperStaffPlugin.Damage.Value;

            if (SniperStaffPlugin.FlatShot.Value && __instance.m_attackProjectile != null)
            {
                Projectile proj = __instance.m_attackProjectile.GetComponent<Projectile>();
                SniperStaffPlugin.ApplyProjectilePhysics(proj);
            }
        }
    }

    // ---- Patch 1b: SAFETY NET — guarantee "ammo present" for our staff only ----
    [HarmonyPatch(typeof(Attack), "HaveAmmo")]
    internal static class AmmoBypassPatch
    {
        private static void Postfix(Attack __instance, ref bool __result)
        {
            if (__instance == null || __instance.m_weapon == null) return;
            if (!SniperStaffPlugin.IsSniperWeapon(__instance.m_weapon)) return;
            __result = true;
        }
    }

    // ---- Patch 2: custom RELOAD sound right AFTER a successful reload ----
    //  The fire sound is the dverger ice cast (set in ApplyFireSound). This plays
    //  our custom clip the moment the reload completes and the weapon becomes
    //  loaded. If the reload is interrupted, the weapon never loads and no sound
    //  plays — so there is nothing to cut short.
    [HarmonyPatch(typeof(Player), "UpdateActionQueue")]
    internal static class ReloadSoundPatch
    {
        private static bool _wasReloading;

        private static void Postfix(Player __instance)
        {
            if (__instance != Player.m_localPlayer) return;
            if (SniperStaffPlugin.ReloadClip == null) return;

            ItemDrop.ItemData weapon = __instance.GetCurrentWeapon();
            bool isOurWeapon = SniperStaffPlugin.IsSniperWeapon(weapon);

            __instance.GetActionProgress(out string _, out float _, out Player.MinorActionData data);

            bool reloadingNow = isOurWeapon
                                && data != null
                                && data.m_type == Player.MinorActionData.ActionType.Reload;

            // The frame the reload LEAVES the queue: if the weapon ended up loaded,
            // it was a successful reload -> play. Otherwise it was interrupted.
            if (_wasReloading && !reloadingNow)
            {
                if (isOurWeapon && __instance.IsWeaponLoaded())
                    PlayReloadSound(__instance.transform.position);
            }

            _wasReloading = reloadingNow;
        }

        private static void PlayReloadSound(Vector3 pos)
        {
            var go = new GameObject("SniperReloadSfx");
            go.transform.position = pos;
            var src = go.AddComponent<AudioSource>();
            src.clip = SniperStaffPlugin.ReloadClip;
            src.volume = Mathf.Clamp01(SniperStaffPlugin.ReloadVolume.Value);
            src.spatialBlend = 1f;   // 3D positional
            src.minDistance = 3f;
            src.maxDistance = 30f;
            src.Play();
            UnityEngine.Object.Destroy(go, SniperStaffPlugin.ReloadClip.length + 0.1f);
        }
    }

    // ============================================================================
    //  CHANGELOG — v1.0.0 (standalone/Galdr-Table mode, first-shot fix, cleanup)
    // ----------------------------------------------------------------------------
    //  ADDED
    //   * _wizardry: bool field, resolved ONCE in RegisterStaff
    //     (Chainloader.PluginInfos.ContainsKey(WizardryGUID)). Replaces the local
    //     lookup that used to live inside BuildRecipe.
    //   * Config section "Sniper.NoWizardry": NW_PierceDamage, NW_FrostDamage,
    //     NW_PierceDamagePerLevel, NW_FrostDamagePerLevel, NW_Velocity, NW_EitrCost,
    //     NW_ReloadTime. Used ONLY when Wizardry is absent (~+35% over baseline,
    //     reload 2.0 -> 1.7s). Accuracy & DamageMultiplier are shared, not duplicated.
    //   * Eff* accessors (EffPierce/EffFrost/EffPiercePerLvl/EffFrostPerLvl/EffEitr/
    //     EffReload/EffVelocity): pick NoWizardry override when _wizardry == false.
    //
    //  FIXED
    //   * First-shot "ArgumentException: The Object you want to instantiate is null"
    //     in Attack.FireProjectileBurst. Cause: the game copies m_attackProjectile
    //     from the shared template into the per-shot Attack BEFORE AttackFirePatch
    //     runs; on shot #1 the shared template's projectile was still null, so the
    //     per-shot working copy was null at Instantiate time (eitr was spent, but no
    //     bolt spawned). Fix: (a) EnsureProjectileReady now writes the resolved
    //     projectile into the staff's SHARED m_attackProjectile on the loading screen;
    //     (b) AttackFirePatch sets BOTH __instance.m_attackProjectile (per-shot copy)
    //     and the shared template. Either alone closes shot #1; both = belt & braces.
    //     VERIFIED: clean logs in both modes (no instantiate-null), first shot fires.
    //
    //  CHANGED
    //   * BuildRecipe(): no-Wizardry branch now crafts on the Galdr Table
    //     ("piece_magetable", lvl 1) with a frost-staff recipe (YggdrasilWood,
    //     FreezeGland, Refined Eitr ["Eitr"], Iron) instead of the old forge recipe.
    //   * ConfigureWeapon(): reads Eff* instead of the raw "Sniper" .Value fields for
    //     pierce/frost/per-level/eitr/reload. Verify-log now prints the active mode.
    //   * AttackFirePatch.Prefix(): velocity now reads SniperStaffPlugin.EffVelocity
    //     instead of Velocity.Value.
    //
    //  REMOVED
    //   * The projectile-resolve block inside ConfigureWeapon (StaffProjectile =
    //     ResolveProjectile(); assign to m_attackProjectile). It ran at registration
    //     when ZNetScene is empty, so it only ever produced a fallback/NULL. The real
    //     assignment happens at world load (EnsureProjectileReady) and lazily on first
    //     fire (AttackFirePatch). Pure dead code; removal changes no runtime behaviour.
    //
    //  POTENTIAL CONFLICTS / THINGS TO WATCH AFTER THESE CHANGES
    //   1. Prefab/item NAMES to verify against LogOutput.log for YOUR build:
    //        - "piece_magetable"  (Galdr Table station). If wrong, the recipe silently
    //          won't appear at the bench. Jotunn logs an unresolved-station warning.
    //        - "YggdrasilWood", "FreezeGland", "Eitr" (Refined Eitr), "Iron"
    //          (vanilla item ids). A typo here = Jotunn can't resolve the requirement
    //          -> no recipe. (Confirmed resolving cleanly in the no-Wizardry log:
    //          "Adding 1 custom recipes to the ObjectDB", no missing-item warnings.)
    //   2. fixReference:true on AddItem resolves these $-keys/prefab names at the
    //      ObjectDB pass. If a name above is bad, the WHOLE item may fail to register,
    //      not just the recipe. Check the log line "Registered RuneStaffSniper".
    //   3. Config-file migration: existing users keep their old [Sniper] values. The
    //      new [Sniper.NoWizardry] section is written with DEFAULTS on first run after
    //      the update. Anyone who tuned [Sniper] for a no-Wizardry game will now get
    //      the buffed NoWizardry numbers instead — tell users to re-check the new
    //      section, or their balance silently changes.
    //   4. Mode is locked at registration (game start). Installing/removing Wizardry
    //      mid-session does NOT re-evaluate _wizardry; a full restart is required for
    //      the recipe/stat set to switch. (Same lifecycle as before — just now it also
    //      governs stats, not only the recipe.)
    //   5. EffVelocity is internal (was: Velocity read directly). If any other patch
    //      or external assembly read SniperStaffPlugin.Velocity for the *effective*
    //      speed, point it at EffVelocity instead, or it'll get the baseline in
    //      no-Wizardry mode.
    //   6. Wizardry-mode behaviour is intended to be byte-for-byte unchanged. If you
    //      see a Wizardry game behaving differently, the most likely cause is the
    //      reload-time path (now EffReload) — confirm EffReload returns ReloadTime.Value
    //      when _wizardry == true.
    // ============================================================================
}