using BepInEx;
using BepInEx.Logging;
using HarmonyLib;
using System.Collections;
using System.Linq;
using System.Reflection;
using TeamCherry.Localization;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityEngine.UI;

namespace Silksong.ReturnToBench;

[BepInDependency("org.silksong-modding.i18n")]
[BepInAutoPlugin(id: "com.demojameson.silksong.returntobench", name: "Return to Bench")]
public partial class ReturnToBenchPlugin : BaseUnityPlugin {
    private static ReturnToBenchPlugin instance = null!;
    private static ManualLogSource logger = null!;
    private static GameObject? returnButton;
    private static MenuButtonList.Entry? entry;
    private static bool returningToBench;
    private const string PAUSE_BENCH = "PAUSE_BENCH";

    private Harmony? harmony;

    private void Awake() {
        instance = this;
        logger = Logger;
        harmony = Harmony.CreateAndPatchAll(Assembly.GetExecutingAssembly());
        SceneManager.activeSceneChanged += OnActiveSceneChanged;
    }

    private void OnDestroy() {
        SceneManager.activeSceneChanged -= OnActiveSceneChanged;

        harmony?.UnpatchSelf();
        if (returnButton) {
            Destroy(returnButton);
        }

        if (entry != null && UIManager._instance) {
            var menuButtonList = UIManager._instance.pauseMenuScreen.GetComponent<MenuButtonList>();
            var entries = menuButtonList.entries.ToList();
            entries.Remove(entry);
            menuButtonList.entries = entries.ToArray();
        }
    }

    private void Update() {
        if (!returnButton) {
            CreateReturnButton();
        }
    }

    private void OnActiveSceneChanged(Scene prev, Scene current) {
        // 如果因为未知原因导致传送中断，通过回到首页重置该变量
        if (returningToBench && current.name == "Menu_Title") {
            returningToBench = false;
        }
    }

    private static void CreateReturnButton() {
        var pauseMenuScreen = UIManager._instance?.pauseMenuScreen;
        if (!pauseMenuScreen) {
            return;
        }

        var controls = pauseMenuScreen.transform.Find("Container/Controls");
        var continueButton = controls?.Find("ContinueButton");
        var exitButton = controls?.Find("ExitButton");
        if (!continueButton || !exitButton) {
            return;
        }

        returnButton = Instantiate(continueButton.gameObject, continueButton.parent);
        returnButton.name = "ReturnToBenchButton";
        returnButton.transform.SetSiblingIndex(exitButton.GetSiblingIndex());
        exitButton.transform.SetSiblingIndex(exitButton.GetSiblingIndex() + 1);

        var pauseMenuButton = returnButton.GetComponent<PauseMenuButton>();
        var menuButtonList = pauseMenuScreen.GetComponent<MenuButtonList>();
        entry = new MenuButtonList.Entry {
            selectable = pauseMenuButton
        };
        var entries = menuButtonList.entries.ToList();
        entries.Insert(entries.Count - 1, entry);
        menuButtonList.entries = entries.ToArray();

        var autoLocalizeTextUI = returnButton.GetComponentInChildren<AutoLocalizeTextUI>();
        autoLocalizeTextUI.Text = new LocalisedString($"Mods.{Id}", PAUSE_BENCH);
    }

    [HarmonyPatch]
    private static class Patches {
        [HarmonyPatch(typeof(PauseMenuButton), nameof(PauseMenuButton.OnSubmit))]
        [HarmonyPostfix]
        private static void PauseMenuButtonOnSubmit(PauseMenuButton __instance) {
            if (__instance.gameObject == returnButton && __instance.interactable && __instance.ih.PauseAllowed &&
                !UIManager.instance.ignoreUnpause) {
                returningToBench = true;
            } else {
                returningToBench = false;
            }
        }

        [HarmonyPatch(typeof(HeroController), nameof(HeroController.CanTakeDamage))]
        [HarmonyPostfix]
        private static void HeroControllerCanTakeDamage(ref bool __result) {
            if (returningToBench) {
                __result = false;
            }
        }

        [HarmonyPatch(typeof(HeroController), nameof(HeroController.CanTakeDamageIgnoreInvul))]
        [HarmonyPostfix]
        private static void HeroControllerCanTakeDamageIgnoreInvul(ref bool __result) {
            if (returningToBench) {
                __result = false;
            }
        }

        [HarmonyPatch(typeof(GameManager), nameof(GameManager.PauseGameToggleByMenu))]
        [HarmonyPostfix]
        private static IEnumerator GameManagerPauseGameToggleByMenu(IEnumerator __result, GameManager __instance) {
            var heroController = HeroController.instance;
            bool origAcceptingInput = heroController.acceptingInput;
            bool origDead = heroController.cState.dead;

            while (__result.MoveNext()) {
                if (returningToBench) {
                    heroController.acceptingInput = false;
                    // 避免在蛆池中传送后灵丝UI异常；heroController.Respawn()方法会清除蛆虫状态
                    // 并且heroController.FixedUpdate()中使hero速度为0
                    heroController.cState.dead = true;
                }
                yield return __result.Current;
            }

            if (returningToBench) {
                if (__instance.IsInSceneTransition || __instance.IsLoadingSceneTransition) {
                    heroController.acceptingInput = origAcceptingInput;
                    heroController.cState.dead = origDead;
                    returningToBench = false;
                    yield break;
                }

                SuppressHeroCollisionForRespawn(heroController);
                AbortActiveBossBattle();
                StopAllSceneMusic();
                __instance.needFirstFadeIn = true;
                // PlayerDead normally runs after HeroController.Die, which disables pause.
                heroController.playerData.disablePause = true;
                __instance.StartCoroutine(__instance.PlayerDead(0f));
            }
        }

        [HarmonyPatch(typeof(HeroController), nameof(HeroController.FinishedEnteringScene))]
        [HarmonyPostfix]
        private static void HeroControllerFinishedEnteringScene(HeroController __instance) {
            if (returningToBench) {
                RestoreSilkAtBench(__instance);
                ResetBossDeathFlags();
                returningToBench = false;
                __instance.proxyFSM.SendEvent("HeroCtrl-EnteringScene");
            }
        }

        private static void SuppressHeroCollisionForRespawn(HeroController heroController) {
            HeroBox.Inactive = true;
            heroController.heroBox.HeroBoxOff();
            heroController.Body.bodyType = RigidbodyType2D.Kinematic;
            heroController.gameObject.layer = 2;
        }

        private static void ResetBossDeathFlags() {
            // The death notification sets a boss-local FSM bool. A scene reload normally
            // clears it, but clear it explicitly in case the bench is in the same scene.
            var activeScene = SceneManager.GetActiveScene();
            foreach (var fsm in Object.FindObjectsByType<PlayMakerFSM>(FindObjectsSortMode.None)) {
                if (!fsm || fsm.gameObject.scene != activeScene) {
                    continue;
                }
                var deadFlag = fsm.FsmVariables.FindFsmBool("Hornet Is Dead");
                if (deadFlag != null) {
                    deadFlag.Value = false;
                }
            }
        }

        private static void RestoreSilkAtBench(HeroController heroController) {
            var playerData = heroController.playerData;

            // Without Sylphsong, reset to the game's normal load state before applying the Silk Heart floor.
            if (!playerData.HasBoundCrestUpgrader) {
                playerData.silk = 0;
                playerData.silkParts = 0;
            }

            // Always enforce the Silk Heart floor. This only adds silk, so Sylphsong never loses energy here.
            heroController.MaxRegenSilkInstant();

            var silkSpool = GameCameras.instance?.silkSpool;
            if (silkSpool) {
                silkSpool.RefreshSilk();
            }
        }

        private static bool HasActiveBossBattle() {
            if (BossSceneController.IsBossScene) {
                return true;
            }
            if (Object.FindObjectsByType<BattleScene>(FindObjectsSortMode.None).Length > 0) {
                return true;
            }
            if (Object.FindObjectsByType<PlayMakerFSM>(FindObjectsSortMode.None).Any(fsm => fsm && fsm.FsmName == "BG Control")) {
                return true;
            }
            foreach (var register in Object.FindObjectsByType<EventRegister>(FindObjectsSortMode.None)) {
                if (register && register.SubscribedEvent == "HORNET DEATH") {
                    return true;
                }
            }
            return false;
        }

        private static void AbortActiveBossBattle() {
            if (!HasActiveBossBattle()) {
                return;
            }

            // Mirror the global events sent by HeroController.Die. This tells boss and
            // arena FSMs that Hornet died without applying death penalties or spawning
            // a corpse. HORNET DEATH is the event used by boss EventRegisters.
            EventRegister.SendEvent(EventRegisterEvents.HeroDeath);
            EventRegister.SendEvent("HORNET DEATH");
            EventRegister.SendEvent(EventRegisterEvents.FsmCancel);

            // Battle gates are separate FSMs and can remain closed when the respawn
            // scene is the same scene as the active battle. Request the quick-open
            // transition before the scene reload.
            foreach (var fsm in Object.FindObjectsByType<PlayMakerFSM>(FindObjectsSortMode.None)) {
                if (fsm && fsm.FsmName == "BG Control") {
                    fsm.SendEvent("BG QUICK OPEN");
                }
            }
        }

        private static void StopAllSceneMusic() {
            var gameManager = GameManager.instance;
            gameManager.AudioManager.StopAndClearMusic();
            gameManager.AudioManager.StopAndClearAtmos();
            var transform = gameManager.AudioManager.transform.Find("Music");
            if (!transform) {
                return;
            }

            var restArea = transform.Find("RestArea")?.GetComponent<PlayMakerFSM>();
            if (restArea) {
                restArea.fsm.Finished = false;
                restArea.SendEventSafe("REST AREA MUSIC STOP FAST");
            }

            var fleaCaravan = transform.Find("FleaCaravan")?.GetComponent<PlayMakerFSM>();
            if (fleaCaravan) {
                fleaCaravan.fsm.Finished = false;
                fleaCaravan.SendEventSafe("FLEA MUSIC STOP FAST");
            }
        }
    }
}
