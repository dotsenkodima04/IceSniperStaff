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
        public const string PluginVersion = "0.9.0";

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
        // registration from a list of candidate prefab names (first that exists wins).
        internal static GameObject StaffProjectile;

        // Custom reload audio clip, loaded from the bundle at registration.
        internal static AudioClip ReloadClip;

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
        }

        private void RegisterStaff()
        {
            try
            {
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

        // Builds the crafting recipe. Prefers the therzieMods Wizardry station and
        // materials when that mod is installed; otherwise falls back to a vanilla forge.
        private static ItemConfig BuildRecipe()
        {
            bool wizardry = Chainloader.PluginInfos.ContainsKey(WizardryGUID);
            RequirementConfig[] reqs;
            string station;
            int stationLevel;

            if (wizardry)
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
                station = "forge";
                stationLevel = 1;
                reqs = new[]
                {
                    new RequirementConfig { Item = "YggdrasilWood", Amount = 20, AmountPerLevel = 10, Recover = true },
                    new RequirementConfig { Item = "Eitr",          Amount = 16, AmountPerLevel =  8, Recover = true },
                    new RequirementConfig { Item = "Crystal",       Amount =  6, AmountPerLevel =  3, Recover = true },
                };
                Log.LogWarning("Recipe: Wizardry NOT installed -> using vanilla fallback recipe at forge.");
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
            shared.m_attack.m_reloadTime = ReloadTime.Value;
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
            dmg.m_pierce = PierceDamage.Value;
            dmg.m_chop = 0f;
            dmg.m_pickaxe = 0f;
            dmg.m_fire = 0f;
            dmg.m_frost = FrostDamage.Value;
            dmg.m_lightning = 0f;
            dmg.m_poison = 0f;
            dmg.m_spirit = 0f;
            shared.m_damages = dmg;

            // --- PER-LEVEL GROWTH (makes upgrading to quality 4 worthwhile) ---
            var dmgPerLvl = vShared.m_damagesPerLevel;
            dmgPerLvl.m_damage = 0f;
            dmgPerLvl.m_blunt = 0f;
            dmgPerLvl.m_slash = 0f;
            dmgPerLvl.m_pierce = PierceDamagePerLevel.Value;
            dmgPerLvl.m_chop = 0f;
            dmgPerLvl.m_pickaxe = 0f;
            dmgPerLvl.m_fire = 0f;
            dmgPerLvl.m_frost = FrostDamagePerLevel.Value;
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
            shared.m_attack.m_attackEitr = EitrCost.Value;       // vanilla Attack spends this & blocks shot if too low
            shared.m_attack.m_attackStamina = 0f;                // magic weapon: no stamina to fire
            shared.m_attack.m_drawStaminaDrain = 0f;             // and no stamina while "loading"

            // --- PROJECTILE: the arbalest gets its projectile from the loaded bolt;
            //     since we removed bolts, give the STAFF its own projectile. ---
            StaffProjectile = ResolveProjectile();
            if (StaffProjectile != null)
                shared.m_attack.m_attackProjectile = StaffProjectile;
            else
                Log.LogError("No projectile candidate found in ZNetScene! Staff cannot fire. " +
                             "Check candidate names against LogOutput / prefab list.");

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
                        ", reloadTime=" + shared.m_attack.m_reloadTime +
                        ", projectile=" + (shared.m_attack.m_attackProjectile != null
                            ? shared.m_attack.m_attackProjectile.name : "NULL"));
            Log.LogDebug("VERIFY damage -> pierce=" + shared.m_damages.m_pierce +
                        " frost=" + shared.m_damages.m_frost +
                        " | perLevel pierce=" + shared.m_damagesPerLevel.m_pierce +
                        " frost=" + shared.m_damagesPerLevel.m_frost +
                        " | maxQuality=" + shared.m_maxQuality +
                        " (multiplier at fire=" + Damage.Value + ")");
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
                atk.m_attackProjectile = SniperStaffPlugin.StaffProjectile;

            float vel = SniperStaffPlugin.Velocity.Value;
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
}