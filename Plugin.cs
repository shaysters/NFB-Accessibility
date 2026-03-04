using BepInEx;
using System;
using System.Collections;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Runtime.InteropServices;
using UnityEngine;
using UnityEngine.UI;
using UnityEngine.EventSystems;
using TMPro;

namespace NFBAccessibility
{
    [BepInPlugin("com.nfb.accessibility", "NFB Accessibility Mod", "1.0.0")]
    public class AccessibilityPlugin : BaseUnityPlugin
    {
        // NVDA controller client
        [DllImport("nvdaControllerClient64.dll", CharSet = CharSet.Unicode)]
        private static extern int nvdaController_speakText(string text);

        [DllImport("nvdaControllerClient64.dll")]
        private static extern int nvdaController_cancelSpeech();

        [DllImport("nvdaControllerClient64.dll")]
        private static extern int nvdaController_testIfRunning();

        // Windows API mouse simulation — used when the game's interaction system
        // relies on Input.GetMouseButtonDown(0) rather than Unity EventSystem events.
        [DllImport("user32.dll")]
        private static extern void mouse_event(uint dwFlags, int dx, int dy, uint dwData, IntPtr dwExtraInfo);
        private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
        private const uint MOUSEEVENTF_LEFTUP   = 0x0004;
        private const uint MOUSEEVENTF_WHEEL    = 0x0800;

        [DllImport("user32.dll")]
        private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, IntPtr dwExtraInfo);
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const byte VK_UP    = 0x26;
        private const byte VK_DOWN  = 0x28;
        private const byte VK_LEFT  = 0x25;
        private const byte VK_RIGHT = 0x27;

        private bool nvdaAvailable = false;
        private object synth;
        private MethodInfo speakMethod;
        private MethodInfo speakAsyncCancelAll;

        // Virtual cursor — our own focus, independent of Unity's EventSystem
        private Selectable[] virtualList  = new Selectable[0];
        private int          virtualIndex = -1;

        // True only when the user explicitly pressed Enter to type in a text field
        private bool inTextFieldMode = false;

        // Track Unity's real selection so we can auto-sync on screen changes
        private GameObject lastUnitySelected;

        // Coroutine handle for queuing button descriptions
        private Coroutine descriptionCoroutine;
        // Track last description spoken to avoid repeating on every button in same dialog
        private string lastDescriptionSpoken = "";

        // Tracks which element was last auto-synced so we can give targeted hints
        private GameObject lastAutoSyncTarget;

        // ── Tips / screen text scanner ────────────────────────────────────────
        // Started on each scene transition (UNITY_SEL→null) and runs indefinitely,
        // reading new text as it appears: loading tips, day titles, story panels, etc.
        // Pauses automatically while the user is actively navigating menus.
        private Coroutine loadingScanCoroutine;
        private System.Collections.Generic.HashSet<string> spokenTips = new System.Collections.Generic.HashSet<string>();
        private float lastNavigationTime = -999f; // timestamp of last arrow/enter key press

        // ── News / headline text scanner ──────────────────────────────────────
        // Runs continuously during broadcast phase to catch news headlines, story
        // choices, and segments as they appear. Faster than the tip scanner so the
        // user can react in time.  Tracks separately from spokenTips so that F3
        // can always re-read headlines on demand.
        private Coroutine headlineScanCoroutine;
        private System.Collections.Generic.HashSet<string> spokenHeadlines = new System.Collections.Generic.HashSet<string>();
        private bool headlineScreenAnnounced = false;

        // ── Incident screen scanner ───────────────────────────────────────────
        // Detects when an Incident Canvas (day story + choice screen) is active
        // and auto-announces the narrative text and available choices once per
        // unique incident (re-announces whenever the narrative text changes).
        private string lastIncidentNarrativeHash = null; // hash of the announced text
        private string lastIncidentTitle         = null; // title last spoken (only re-spoken when day changes)
        // Cached IncidentController MonoBehaviour — found once per scene entry.
        // Used to read m_ChoiceButtons/m_ChoiceShouldAppear (the authoritative
        // choice list for the current step) and m_PauseMenuCanvas.
        private MonoBehaviour _incidentController = null;
        // Fallback navigation list for Incident Canvas when IC reflection fails.
        private Selectable[] _incidentMergedList = null;

        // ── Calls machine (phone) scanner ─────────────────────────────────────
        // Detects incoming calls during broadcast, announces the caller's name,
        // and lets Enter answer the call by invoking the flashing button.
        private MonoBehaviour _callsMachine          = null; // cached CallsMachine (broadcast)
        private MonoBehaviour _flashingCallsButton   = null; // currently flashing line button
        private string        _lastCallsAnnouncedName = null; // last caller name spoken
        // Home phone (Telephone) — uses ForceClickAnswerButton(), same as TutorialController
        private MonoBehaviour _telephone             = null; // cached Telephone MonoBehaviour
        private bool          _telephoneRingingAnnounced = false;

        // ── Actionable switch scanner ──────────────────────────────────────────
        // Finds Switch/FanSwitch/PossessableSwitch instances that are off and
        // need the player's attention, announces them, and lets Enter activate them.
        // This runs without requiring camera aim — same pattern as ScanForTelephone.
        private MonoBehaviour _actionableSwitch          = null;
        private bool          _actionableSwitchAnnounced = false;
        private float         _switchActivatedAt         = -999f; // realtimeSinceStartup of last activation
        // Tracks switches we've already activated this scene so FanSwitch (no isOn field)
        // doesn't get re-announced after its cooldown expires.
        private System.Collections.Generic.HashSet<int> _activatedSwitchIds = new System.Collections.Generic.HashSet<int>();

        // ── Rushes room scanner ───────────────────────────────────────────────
        // Detects when the rushes room is active, waits for the intro to end,
        // then reads out any visible statistics/progress text on screen.
        private bool rushesRoomAnnounced = false;
        private bool rushesIntroWasSeen  = false;
        private float rushesRoomFoundAt  = -1f;

        // ── Camera assignment watcher ──────────────────────────────────────────
        // Runs during broadcast. Announces the full lineup when cameras first get
        // content, then announces individual changes (new guest, new segment, etc.).
        private Coroutine cameraWatchCoroutine;
        private string[] lastCameraAssignments = new string[5]; // 1-indexed; [0] unused
        private string[] lastCameraClipNames   = new string[5]; // tracks clip names for ad detection
        private bool cameraLineupSpoken = false;
        private int lastLiveCamera = -1; // VisionMixer.currentScreen (1-indexed), -1 = unknown
        private int lastSscIdx = -2;     // -2=unset; tracks currentScreenSetChangeIndex for segment transitions
        private MonoBehaviour cachedBackWallClock = null;
        private float _lastClockTime = float.MaxValue;
        private bool[] _clockThresholdFired = new bool[4]; // 120, 60, 30, 10 s
        private bool _clockWasRunning = false;
        private string lastBroadcastSpeaker = null; // current broadcast-level speaker across all cameras

        // ── Subtitle speaker tracker ───────────────────────────────────────────
        // Watches the subtitle canvas. When the speaker changes ("Julia: ..."),
        // cross-references with camera VideoClip source names to say e.g.
        // "Julia, camera 3." If the clip name doesn't contain the speaker name,
        // falls back to "Julia speaking." so the player knows who to cut to.
        private string lastSubtitleSpeaker = null;
        // Raw VideoClip source names (asset names) per camera, populated by
        // GetCameraAssignment. May contain person names even when VideoInfo.VideoName
        // strips them to a generic "Studio" label.
        private string[] cameraClipSourceNames = new string[5]; // 1-indexed
        // Pending delayed headline choice announcement (fires at m_ShowChoicesAtSeconds).
        private string _pendingChoiceA = null;
        private string _pendingChoiceB = null;
        private float  _pendingChoiceAt = 0f;
        private string _pendingChoiceClipKey = null;

        // ── Game-world / broadcast state ──────────────────────────────────────
        // Room object hover detection (home phase / between broadcasts)
        private string lastHoveredObjectName = null;
        // Separate tracker used exclusively by DoWorldHover (3D camera raycast).
        // Kept separate from lastHoveredObjectName so CheckPointerOverGameObject and
        // DoWorldHover don't reset each other's state and trigger repeat announcements.
        private string lastHoveredWorldName = null;
        // The PossessableSwitch component (if any) on the last 3D-hovered object.
        // Set by DoWorldHover, cleared when the player looks away. Used by the
        // Enter-key handler so the player can toggle any switch they aim at.
        private MonoBehaviour lastHoveredSwitch = null;

        // Last non-Selectable world object that was announced and might be clickable
        // (e.g. the "Answer Call" phone button). Enter key activates it when no menu is open.
        private GameObject lastClickableWorldObject = null;

        // Last UI-layer element detected by hover (for Enter key → WorldSpace canvas click).
        // Separate from lastClickableWorldObject, which requires a Button/EventTrigger.
        private GameObject lastHoveredUIObject = null;

        // Tape keyboard system (Shift+1-9 to select, Alt+1-3 to load into slot)
        private System.Collections.Generic.List<GameObject> tapeInventory =
            new System.Collections.Generic.List<GameObject>();
        private int tapeSelectedIndex = -1;


        // Debug log
        private string logPath;

        // ── Localisation ─────────────────────────────────────────────────────
        // Auto-detects Windows UI language; can be overridden in
        // BepInEx/config/NFBAccessibility.cfg  →  language=fr
        //
        // Keys used throughout the mod (format tokens: {0}, {1} …):
        //   mod_loaded, tape_select_hint, tape_loaded, tape_not_available,
        //   tape_none_selected, tape_not_found, tape_slot_not_found,
        //   tape_slot_not_ready, tape_read_error, tape_load_fail,
        //   on_camera, no_cam_found, activated, text_field, button,
        //   second_confirm, continue_hint

        private static System.Collections.Generic.Dictionary<string, string> _lang;

        // ── Camera overrides (from config file) ───────────────────────────────
        // Maps segment clip-name prefix (first 5 chars, e.g. "01-01") to a
        // per-camera-number name supplied by the user in NFBAccessibility.cfg.
        // Used for tutorial segments where automatic detection cannot identify
        // the person on each camera from game data alone.
        private static System.Collections.Generic.Dictionary<
            string,
            System.Collections.Generic.Dictionary<int, string>> _cameraOverrides;

        private static string CfgPath() =>
            System.IO.Path.Combine(
                UnityEngine.Application.dataPath, "..", "BepInEx", "config", "NFBAccessibility.cfg");

        private static void InitCameraOverrides()
        {
            _cameraOverrides = new System.Collections.Generic.Dictionary<
                string,
                System.Collections.Generic.Dictionary<int, string>>();

            string path = CfgPath();
            if (!System.IO.File.Exists(path)) return;

            foreach (var raw in System.IO.File.ReadAllLines(path))
            {
                string t = raw.Trim();
                if (t.StartsWith("#") || string.IsNullOrEmpty(t)) continue;
                // cam_override.<prefix>.<camNum>=<name>
                if (!t.StartsWith("cam_override.", StringComparison.OrdinalIgnoreCase)) continue;
                string rest = t.Substring("cam_override.".Length);
                int dot = rest.IndexOf('.');
                if (dot < 0) continue;
                string prefix = rest.Substring(0, dot);
                string tail   = rest.Substring(dot + 1);
                int eq = tail.IndexOf('=');
                if (eq < 0) continue;
                int camNum;
                if (!int.TryParse(tail.Substring(0, eq).Trim(), out camNum)) continue;
                string name = tail.Substring(eq + 1).Trim();
                if (string.IsNullOrEmpty(name)) continue;
                if (!_cameraOverrides.ContainsKey(prefix))
                    _cameraOverrides[prefix] =
                        new System.Collections.Generic.Dictionary<int, string>();
                _cameraOverrides[prefix][camNum] = name;
            }
        }

        private static void InitLang()
        {
            // ── Detect language ───────────────────────────────────────────
            string code = "en";

            // 1. Config file override
            string cfgPath = System.IO.Path.Combine(
                UnityEngine.Application.dataPath, "..", "BepInEx", "config", "NFBAccessibility.cfg");
            if (System.IO.File.Exists(cfgPath))
            {
                foreach (var line in System.IO.File.ReadAllLines(cfgPath))
                {
                    string t = line.Trim();
                    if (t.StartsWith("language=", StringComparison.OrdinalIgnoreCase))
                    {
                        code = t.Substring(9).Trim().ToLower();
                        break;
                    }
                }
            }
            else
            {
                // 2. Windows UI culture (e.g. "fr-FR" → "fr")
                string culture = System.Globalization.CultureInfo.CurrentUICulture.TwoLetterISOLanguageName.ToLower();
                if (culture != "en") code = culture;
            }

            // ── Translation tables ────────────────────────────────────────
            // Each nested dict maps key → phrase.
            // Only the mod's own procedural strings are translated here.
            // Game text (tape names, button labels) is always in English.

            var en = new System.Collections.Generic.Dictionary<string, string>
            {
                {"mod_loaded",          "Accessibility mod loaded."},
                {"tape_select_hint",    "Press Alt and 1 through 3 to load into a player slot."},
                {"tape_loaded",         "{0} loaded into player slot {1}."},
                {"tape_not_available",  "Tape {0} not available."},
                {"tape_none_selected",  "No tape selected. Press Shift and a number to select a tape first."},
                {"tape_not_found",      "No tapes found. Make sure you are at the broadcast desk."},
                {"tape_slot_not_found", "Player slot {0} not found. Make sure you are at the broadcast desk."},
                {"tape_slot_not_ready", "Player slot {0} not ready."},
                {"tape_read_error",     "Could not read tape data."},
                {"tape_load_fail",      "Failed to load tape."},
                {"on_camera",           "{0}, camera {1}."},
                {"no_cam_found",        "No camera assignments found."},
                {"activated",           "Activated."},
                {"text_field",          "text field"},
                {"button",              "button"},
                {"second_confirm",      "Second confirmation required. Navigate to Overwrite Existing and press Enter to confirm."},
                {"continue_hint",       "Press Enter to start playing"},
            };

            var fr = new System.Collections.Generic.Dictionary<string, string>
            {
                {"mod_loaded",          "Mod d'accessibilité chargé."},
                {"tape_select_hint",    "Appuyez sur Alt et 1 à 3 pour charger dans un lecteur."},
                {"tape_loaded",         "{0} chargé dans le lecteur {1}."},
                {"tape_not_available",  "Cassette {0} non disponible."},
                {"tape_none_selected",  "Aucune cassette sélectionnée. Appuyez sur Maj et un chiffre."},
                {"tape_not_found",      "Aucune cassette trouvée. Assurez-vous d'être à la régie."},
                {"tape_slot_not_found", "Lecteur {0} introuvable. Assurez-vous d'être à la régie."},
                {"tape_slot_not_ready", "Lecteur {0} non prêt."},
                {"tape_read_error",     "Impossible de lire les données de la cassette."},
                {"tape_load_fail",      "Échec du chargement de la cassette."},
                {"on_camera",           "{0}, caméra {1}."},
                {"no_cam_found",        "Aucune assignation de caméra trouvée."},
                {"activated",           "Activé."},
                {"text_field",          "champ de texte"},
                {"button",              "bouton"},
                {"second_confirm",      "Deuxième confirmation requise. Naviguez vers Écraser et appuyez sur Entrée."},
                {"continue_hint",       "Appuyez sur Entrée pour jouer"},
            };

            var de = new System.Collections.Generic.Dictionary<string, string>
            {
                {"mod_loaded",          "Barrierefreiheits-Mod geladen."},
                {"tape_select_hint",    "Alt und 1 bis 3 drücken, um in einen Player zu laden."},
                {"tape_loaded",         "{0} in Player {1} geladen."},
                {"tape_not_available",  "Kassette {0} nicht verfügbar."},
                {"tape_none_selected",  "Keine Kassette ausgewählt. Shift und eine Zahl drücken."},
                {"tape_not_found",      "Keine Kassetten gefunden. Bitte am Sendepult stehen."},
                {"tape_slot_not_found", "Player {0} nicht gefunden. Bitte am Sendepult stehen."},
                {"tape_slot_not_ready", "Player {0} nicht bereit."},
                {"tape_read_error",     "Kassettendaten konnten nicht gelesen werden."},
                {"tape_load_fail",      "Kassette konnte nicht geladen werden."},
                {"on_camera",           "{0}, Kamera {1}."},
                {"no_cam_found",        "Keine Kamerabelegung gefunden."},
                {"activated",           "Aktiviert."},
                {"text_field",          "Textfeld"},
                {"button",              "Schaltfläche"},
                {"second_confirm",      "Zweite Bestätigung erforderlich. Zu Überschreiben navigieren und Enter drücken."},
                {"continue_hint",       "Enter drücken zum Spielen"},
            };

            var es = new System.Collections.Generic.Dictionary<string, string>
            {
                {"mod_loaded",          "Mod de accesibilidad cargado."},
                {"tape_select_hint",    "Pulse Alt y 1 a 3 para cargar en un reproductor."},
                {"tape_loaded",         "{0} cargado en el reproductor {1}."},
                {"tape_not_available",  "Cinta {0} no disponible."},
                {"tape_none_selected",  "Ninguna cinta seleccionada. Pulse Shift y un número."},
                {"tape_not_found",      "No se encontraron cintas. Asegúrese de estar en la mesa de control."},
                {"tape_slot_not_found", "Reproductor {0} no encontrado. Asegúrese de estar en la mesa de control."},
                {"tape_slot_not_ready", "Reproductor {0} no listo."},
                {"tape_read_error",     "No se pudieron leer los datos de la cinta."},
                {"tape_load_fail",      "Error al cargar la cinta."},
                {"on_camera",           "{0}, cámara {1}."},
                {"no_cam_found",        "No se encontraron asignaciones de cámara."},
                {"activated",           "Activado."},
                {"text_field",          "campo de texto"},
                {"button",              "botón"},
                {"second_confirm",      "Se requiere segunda confirmación. Navegue a Sobrescribir y pulse Intro."},
                {"continue_hint",       "Pulsa Intro para jugar"},
            };

            var nl = new System.Collections.Generic.Dictionary<string, string>
            {
                {"mod_loaded",          "Toegankelijkheidsmod geladen."},
                {"tape_select_hint",    "Druk op Alt en 1 tot 3 om in een speler te laden."},
                {"tape_loaded",         "{0} geladen in speler {1}."},
                {"tape_not_available",  "Cassette {0} niet beschikbaar."},
                {"tape_none_selected",  "Geen cassette geselecteerd. Druk op Shift en een cijfer."},
                {"tape_not_found",      "Geen cassettes gevonden. Zorg dat u bij de uitzendtafel staat."},
                {"tape_slot_not_found", "Speler {0} niet gevonden. Zorg dat u bij de uitzendtafel staat."},
                {"tape_slot_not_ready", "Speler {0} niet gereed."},
                {"tape_read_error",     "Cassettegegevens konden niet worden gelezen."},
                {"tape_load_fail",      "Laden van cassette mislukt."},
                {"on_camera",           "{0}, camera {1}."},
                {"no_cam_found",        "Geen cameraopdrachten gevonden."},
                {"activated",           "Geactiveerd."},
                {"text_field",          "tekstveld"},
                {"button",              "knop"},
                {"second_confirm",      "Tweede bevestiging vereist. Navigeer naar Overschrijven en druk op Enter."},
                {"continue_hint",       "Druk op Enter om te spelen"},
            };

            var tables = new System.Collections.Generic.Dictionary<string,
                System.Collections.Generic.Dictionary<string, string>>
            {
                {"en", en}, {"fr", fr}, {"de", de}, {"es", es}, {"nl", nl},
                // Regional variants mapped to base language
                {"fr-be", fr}, {"fr-ch", fr}, {"fr-ca", fr},
                {"de-at", de}, {"de-ch", de},
                {"es-mx", es}, {"es-ar", es}, {"es-419", es},
            };

            if (!tables.TryGetValue(code, out _lang))
                tables.TryGetValue(code.Split('-')[0], out _lang);
            if (_lang == null) _lang = en;
        }

        // Returns the localised string for key, with optional format arguments.
        private static string T(string key, params object[] args)
        {
            string template;
            if (_lang == null || !_lang.TryGetValue(key, out template))
                template = key; // fallback: return the key itself
            return args.Length == 0 ? template : string.Format(template, args);
        }

        void Awake()
        {
            Logger.LogInfo("NFB Accessibility Mod loading...");

            // Set up debug log file (cleared each launch)
            logPath = System.IO.Path.Combine(
                UnityEngine.Application.dataPath, "..", "BepInEx", "NFBAccessibility_debug.log");
            try { System.IO.File.WriteAllText(logPath, "=== NFB Accessibility Debug Log ===\n"); }
            catch { }

            InitLang();
            InitCameraOverrides();

            nvdaAvailable = TryInitNvda();
            if (!nvdaAvailable)
            {
                Logger.LogInfo("NVDA not available, falling back to SAPI...");
                InitSapi();
            }

            Speak(T("mod_loaded"));
        }

        void Update()
        {
            if (EventSystem.current == null) return;

            // ── Navigation ──
            // inTextFieldMode is only true when the user explicitly pressed Enter to type.
            // We don't use Unity's isFocused because the game forces fields to stay focused.

            if (Input.GetKeyDown(KeyCode.DownArrow) && !inTextFieldMode)
            { MoveVirtual(+1); }

            else if (Input.GetKeyDown(KeyCode.UpArrow) && !inTextFieldMode)
            { MoveVirtual(-1); }

            // ── Left/Right adjust the slider under the virtual cursor ──
            else if ((Input.GetKeyDown(KeyCode.LeftArrow) || Input.GetKeyDown(KeyCode.RightArrow)) && !inTextFieldMode)
                AdjustSlider(Input.GetKeyDown(KeyCode.RightArrow) ? 1 : -1);

            // ── Activate current virtual item, or click last announced world object ──
            else if (Input.GetKeyDown(KeyCode.Return) || Input.GetKeyDown(KeyCode.KeypadEnter))
            {
                // Broadcast phone: flashing CallsMachine button.
                if (_flashingCallsButton != null && _flashingCallsButton.gameObject.activeInHierarchy
                    && !HasVisibleScreenSpaceMenu())
                {
                    AnswerIncomingCall();
                }
                // Home phone / intercom: ringing Telephone.
                else if (_telephone != null && _telephoneRingingAnnounced
                    && _telephone.gameObject.activeInHierarchy
                    && !HasVisibleScreenSpaceMenu())
                {
                    AnswerTelephone();
                }
                // Actionable switch (trip switch, circuit breaker, etc.): off and needs turning on.
                else if (_actionableSwitch != null && _actionableSwitchAnnounced
                    && _actionableSwitch.gameObject.activeInHierarchy
                    && !HasVisibleScreenSpaceMenu())
                {
                    ActivateActionableSwitch();
                }
                // Only trust virtualIndex when a screen-space menu is actually visible.
                // If no menu is visible, virtualList is stale (the menu hid without
                // sending a UNITY_SEL null / REFRESH count=0), so fall through to
                // ClickLastWorldObject() to handle WorldSpace / 3D interactions.
                else if (virtualIndex >= 0 && HasVisibleScreenSpaceMenu())
                    ActivateVirtual();
                else
                    ClickLastWorldObject();
            }

            // ── Escape exits text field mode; when not in a field, pass through to the game ──
            else if (Input.GetKeyDown(KeyCode.Escape) && inTextFieldMode)
                ExitTextField();

            // ── JKLI: D-pad equivalent (I=up, K=down, J=left, L=right) ──
            // Only active during gameplay (no menu, no text field) so J/K/L/I are still
            // typeable in text fields and usable for menu navigation when a menu is open.
            // No spoken announcement — the D-pad fires silently.
            if (!inTextFieldMode && !HasVisibleScreenSpaceMenu())
            {
                if      (Input.GetKeyDown(KeyCode.I)) SimulateDPad(VK_UP);
                else if (Input.GetKeyDown(KeyCode.K)) SimulateDPad(VK_DOWN);
                else if (Input.GetKeyDown(KeyCode.J)) SimulateDPad(VK_LEFT);
                else if (Input.GetKeyDown(KeyCode.L)) SimulateDPad(VK_RIGHT);
            }

            // ── Room object hover — only when no menu is open ────────────────────────────
            if (!inTextFieldMode && virtualIndex < 0 && !HasVisibleScreenSpaceMenu())
                CheckPointerOverGameObject();
            // 3D camera hover + WorldSpace prompt tracker run independently: the camera
            // raycast doesn't use mouse position so the HUD's Selectables don't matter.
            if (!inTextFieldMode && virtualIndex < 0)
                DoWorldHover();

            // ── Tape keyboard — only during gameplay (no menu) ────────────────────────────
            if (!inTextFieldMode && !HasVisibleScreenSpaceMenu())
                HandleTapeKeys();

            // ── Broadcast camera announce — runs even with broadcast UI visible ──────────
            if (!inTextFieldMode)
                HandleBroadcastKeys();

            // ── Auto-sync when the game moves Unity focus on its own (new screens) ──
            GameObject unitySelected = EventSystem.current.currentSelectedGameObject;
            if (unitySelected != lastUnitySelected)
            {
                Log("UNITY_SEL " + (unitySelected?.name ?? "null")
                    + " | prev=" + (lastUnitySelected?.name ?? "null")
                    + " | vIdx=" + virtualIndex);
                lastUnitySelected = unitySelected;

                if (unitySelected == null && virtualIndex == -1)
                {
                    // Scene transition started — clear virtual list immediately so the
                    // scanners are not blocked by HasActiveMenuItems() during loading.
                    virtualList  = new Selectable[0];
                    virtualIndex = -1;

                    if (loadingScanCoroutine  != null) StopCoroutine(loadingScanCoroutine);
                    if (headlineScanCoroutine != null) StopCoroutine(headlineScanCoroutine);
                    if (cameraWatchCoroutine  != null) StopCoroutine(cameraWatchCoroutine);
                    // Do NOT clear spokenTips/spokenHeadlines here — this event fires on
                    // every menu-close as well as genuine scene loads. Clearing would cause
                    // persistent prompts like "Answer Call" to be re-announced every time
                    // the player exits a menu. The sets are cleared only at Start() so they
                    // reset once per game launch, which is the correct behaviour.
                    lastHoveredObjectName = null;
                    lastHoveredWorldName = null;
                    lastHoveredSwitch = null;
                    lastClickableWorldObject = null;
                    lastHoveredUIObject = null;
                    tapeInventory.Clear();
                    tapeSelectedIndex = -1;
                    System.Array.Clear(lastCameraAssignments, 0, lastCameraAssignments.Length);
                    System.Array.Clear(lastCameraClipNames,   0, lastCameraClipNames.Length);
                    cameraLineupSpoken = false;
                    lastLiveCamera = -1;
                    lastBroadcastSpeaker = null;
                    cachedVisionMixer = null;
                    cachedSequenceController = null;
                    seqCtrlDiagDone = false;
                    clipMatchDumpDone = false;
                    srtDiagDone = false;
                    headlineScreenAnnounced   = false;
                    lastIncidentNarrativeHash = null;
                    lastIncidentTitle         = null;
                    _incidentController       = null;
                    _incidentMergedList       = null;
                    _callsMachine             = null;
                    _flashingCallsButton      = null;
                    _lastCallsAnnouncedName   = null;
                    _telephone                = null;
                    _telephoneRingingAnnounced = false;
                    _actionableSwitch          = null;
                    _actionableSwitchAnnounced = false;
                    _activatedSwitchIds.Clear();
                    _broadcastChoicesDumped = false;
                    _pendingChoiceA = null; _pendingChoiceB = null;
                    _pendingChoiceAt = 0f; _pendingChoiceClipKey = null;
                    lastSscIdx = -2;
                    cachedBackWallClock = null;
                    _clockDiagDone = false;
                    _lastClockTime = float.MaxValue;
                    _clockThresholdFired = new bool[4];
                    _clockWasRunning = false;
                    lastSubtitleSpeaker = null;
                    rushesRoomAnnounced = false;
                    rushesIntroWasSeen  = false;
                    rushesRoomFoundAt   = -1f;
                    System.Array.Clear(cameraClipSourceNames, 0, cameraClipSourceNames.Length);
                    loadingScanCoroutine  = StartCoroutine(ScanForTipsCoroutine());
                    headlineScanCoroutine = StartCoroutine(ScanForHeadlinesCoroutine());
                    cameraWatchCoroutine  = StartCoroutine(ScanForCameraChangesCoroutine());
                }
                else if (unitySelected != null)
                {
                    // New element focused — auto-sync virtual cursor.
                    // Do NOT stop the scanner here; it continues running in the game world.
                    if (virtualIndex == -1)
                    {
                        Log("AUTO_SYNC to " + unitySelected.name);
                        SyncVirtualTo(unitySelected);
                    }
                }
            }
        }

        // ── Virtual cursor ───────────────────────────────────────────────────

        private void MoveVirtual(int delta)
        {
            lastNavigationTime = Time.time; // pause tip scanner while user navigates menus

            // Capture the item currently under the cursor BEFORE rebuilding the list.
            Selectable prevSel = (virtualIndex >= 0 && virtualIndex < virtualList.Length)
                ? virtualList[virtualIndex] : null;

            // On the Incident Canvas, use IncidentController's own m_ChoiceButtons
            // filtered by m_ChoiceShouldAppear. This is the authoritative choice list
            // and excludes unrelated overlay buttons (phone call panel, etc.).
            // When the pause menu is open inside the incident canvas, fall through to
            // normal RefreshList so the pause menu buttons are navigable.
            Canvas activeCanvas = GetActiveMenuCanvas();
            bool onIncidentCanvas = activeCanvas != null &&
                activeCanvas.name.IndexOf("Incident", StringComparison.OrdinalIgnoreCase) >= 0;

            if (onIncidentCanvas && !IncidentPauseMenuOpen())
            {
                var icChoices = GetActiveIncidentChoices();
                if (icChoices != null && icChoices.Length > 0)
                {
                    virtualList = icChoices;
                    _incidentMergedList = icChoices; // cache for same-step reuse
                }
                else if (_incidentMergedList != null)
                {
                    virtualList = _incidentMergedList; // IC not ready yet — use cache
                }
                else
                {
                    RefreshList(); // last resort fallback
                    _incidentMergedList = (Selectable[])virtualList.Clone();
                }
            }
            else
            {
                _incidentMergedList = null;
                RefreshList();
            }

            if (virtualList.Length == 0)
            {
                var dbgCanvas = GetActiveMenuCanvas();
                Log("NO_ITEMS canvas=" + (dbgCanvas?.name ?? "null")
                    + " sortOrder=" + (dbgCanvas != null ? dbgCanvas.sortingOrder.ToString() : "?")
                    + " | unitySelected=" + (EventSystem.current.currentSelectedGameObject?.name ?? "null"));
                // Only announce once every 5 seconds to avoid spam during gameplay
                if (Time.time - lastNoItemsTime > 5f)
                {
                    lastNoItemsTime = Time.time;
                    Speak("No menu items. Use game controls.");
                }
                return;
            }

            if (virtualIndex < 0)
                virtualIndex = delta > 0 ? 0 : virtualList.Length - 1;
            else
                virtualIndex = (virtualIndex + delta + virtualList.Length) % virtualList.Length;

            // Don't re-announce if we wrapped back to the same item (only when list has multiple items).
            if (virtualList[virtualIndex] == prevSel && virtualList.Length > 1) return;

            ReadVirtual();
        }

        private void ReadVirtual()
        {
            if (virtualIndex >= 0 && virtualIndex < virtualList.Length)
                AnnounceElement(virtualList[virtualIndex].gameObject);
            else
                Speak("Nothing selected");
        }

        // Returns the valid choice buttons for the current incident step by reading
        // m_ChoiceButtons and m_ChoiceShouldAppear from the cached IncidentController.
        // Returns null if the controller is not yet available.
        private Selectable[] GetActiveIncidentChoices()
        {
            if (_incidentController == null) return null;
            var t = _incidentController.GetType();
            var btns = t.GetField("m_ChoiceButtons", _bf)?.GetValue(_incidentController) as Button[];
            var show = t.GetField("m_ChoiceShouldAppear", _bf)?.GetValue(_incidentController) as bool[];
            if (btns == null || btns.Length == 0) return null;
            var result = new System.Collections.Generic.List<Selectable>();
            for (int i = 0; i < btns.Length; i++)
            {
                if (btns[i] == null || !btns[i].gameObject.activeInHierarchy) continue;
                if (show != null && i < show.Length && !show[i]) continue;
                result.Add(btns[i]);
            }
            return result.Count > 0 ? result.ToArray() : null;
        }

        // Returns true when the incident pause menu canvas is active and open.
        // When true, MoveVirtual must use normal navigation so the pause menu
        // buttons are reachable rather than being masked by the incident choice lock.
        private bool IncidentPauseMenuOpen()
        {
            if (_incidentController == null) return false;
            var f = _incidentController.GetType().GetField("m_PauseMenuCanvas", _bf);
            var c = f?.GetValue(_incidentController) as Canvas;
            return c != null && c.gameObject.activeInHierarchy;
        }

        private void ActivateVirtual()
        {
            if (virtualIndex < 0 || virtualList.Length == 0) return;
            var go = virtualList[virtualIndex].gameObject;

            // Button — clear EventSystem selection first so the game's Submit handler
            // doesn't also fire onClick on the same frame (which caused "going back").
            // Reset virtualIndex so the new screen's auto-sync fires when it loads.
            var btn = go.GetComponent<Button>();
            if (btn != null && btn.IsInteractable())
            {
                Log("ACTIVATE btn=" + go.name);
                EventSystem.current.SetSelectedGameObject(null);
                virtualIndex = -1;
                btn.onClick.Invoke();
                return;
            }

            // Toggle
            var tog = go.GetComponent<Toggle>();
            if (tog != null && tog.IsInteractable()) { tog.isOn = !tog.isOn; ReadVirtual(); return; }

            // TMP InputField — focus it for typing
            var tmpF = go.GetComponent<TMP_InputField>();
            if (tmpF != null)
            {
                EventSystem.current.SetSelectedGameObject(go);
                tmpF.ActivateInputField();
                inTextFieldMode = true;
                Speak("Editing. Press Escape when done.");
                return;
            }

            // Standard InputField
            var stdF = go.GetComponent<InputField>();
            if (stdF != null)
            {
                EventSystem.current.SetSelectedGameObject(go);
                stdF.ActivateInputField();
                inTextFieldMode = true;
                Speak("Editing. Press Escape when done.");
                return;
            }

            // Slider — focus it so arrow keys can adjust value
            var sld = go.GetComponent<Slider>();
            if (sld != null)
            {
                EventSystem.current.SetSelectedGameObject(go);
                sld.Select();
                Speak("Use left and right arrows to adjust.");
                return;
            }
        }

        private void AdjustSlider(int direction)
        {
            if (virtualIndex < 0 || virtualIndex >= virtualList.Length) return;
            var sld = virtualList[virtualIndex].gameObject.GetComponent<Slider>();
            if (sld == null) return;

            float range = sld.maxValue - sld.minValue;
            float step  = range > 0 ? range / 20f : 1f; // ~5% per key press
            sld.value   = Mathf.Clamp(sld.value + direction * step, sld.minValue, sld.maxValue);

            int pct = range > 0 ? Mathf.RoundToInt((sld.value - sld.minValue) / range * 100f) : 0;
            Speak(pct + " percent");
            lastSliderValue = sld.value;
        }

        private void ExitTextField()
        {
            var cur = EventSystem.current.currentSelectedGameObject;
            if (cur != null)
            {
                cur.GetComponent<TMP_InputField>()?.DeactivateInputField();
                cur.GetComponent<InputField>()?.DeactivateInputField();
                EventSystem.current.SetSelectedGameObject(null);
            }
            inTextFieldMode = false;
            Speak("Done.");
        }

        private void SyncVirtualTo(GameObject go)
        {
            lastDescriptionSpoken = ""; // New screen — allow all descriptions to speak fresh
            lastAutoSyncTarget = go;    // Remember what the game auto-focused for hint logic
            RefreshList();
            for (int i = 0; i < virtualList.Length; i++)
            {
                if (virtualList[i].gameObject == go)
                {
                    virtualIndex = i;

                    // On the Incident Canvas, INCIDENT_SCREEN announces the story text.
                    // Don't also announce the button label here — it would overlap.
                    // Reset the merged navigation list so this new step starts fresh.
                    bool onIncident = false;
                    for (var p = go.transform; p != null; p = p.parent)
                    {
                        var c = p.GetComponent<Canvas>();
                        if (c != null && c.name.IndexOf("Incident", StringComparison.OrdinalIgnoreCase) >= 0)
                        { onIncident = true; break; }
                    }
                    if (onIncident) _incidentMergedList = (Selectable[])virtualList.Clone(); // lock list to this step's buttons
                    else AnnounceElement(go);
                    return;
                }
            }
        }

        // Returns the root canvas that contains Unity's currently focused element,
        // or the highest sort-order canvas that actually has Selectables if nothing is focused.
        private Canvas GetActiveMenuCanvas()
        {
            var focused = EventSystem.current?.currentSelectedGameObject;
            if (focused != null)
            {
                var c = focused.GetComponentInParent<Canvas>();
                if (c != null) return c.rootCanvas;
            }

            // Fallback: highest sort-order root canvas that has at least one active Selectable.
            // This skips empty overlay/debug canvases (e.g. "Canvas - Debug" sortOrder=10)
            // that have no navigable elements and would produce "No items on screen".
            var allSelectables = Selectable.allSelectablesArray;
            Canvas best = null;
            int bestOrder = int.MinValue;
            foreach (var c in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!c.gameObject.activeInHierarchy) continue;
                if (c != c.rootCanvas) continue;
                if (c.sortingOrder <= bestOrder) continue;

                // Only consider canvases that contain at least one active Selectable
                bool hasAny = false;
                foreach (var s in allSelectables)
                {
                    if (s == null || !s.gameObject.activeInHierarchy) continue;
                    var sc = s.GetComponentInParent<Canvas>();
                    if (sc != null && sc.rootCanvas == c) { hasAny = true; break; }
                }
                if (hasAny) { bestOrder = c.sortingOrder; best = c; }
            }
            return best;
        }

        private void RefreshList()
        {
            var all = Selectable.allSelectablesArray;
            var menuCanvas = GetActiveMenuCanvas();

            int count = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var s = all[i];
                if (s == null || !s.gameObject.activeInHierarchy) continue;
                // Skip items that are hidden by a parent CanvasGroup (e.g. menus faded out during gameplay)
                if (!IsActuallyVisible(s.gameObject)) continue;
                // Only include elements in the active menu canvas
                if (menuCanvas != null)
                {
                    var sc = s.GetComponentInParent<Canvas>();
                    if (sc == null || sc.rootCanvas != menuCanvas) continue;
                }
                bool isInput = s.GetComponent<TMP_InputField>() != null ||
                               s.GetComponent<InputField>() != null;
                if (s.IsInteractable() || isInput) count++;
            }

            var list = new Selectable[count];
            int idx = 0;
            for (int i = 0; i < all.Length; i++)
            {
                var s = all[i];
                if (s == null || !s.gameObject.activeInHierarchy) continue;
                if (!IsActuallyVisible(s.gameObject)) continue;
                if (menuCanvas != null)
                {
                    var sc = s.GetComponentInParent<Canvas>();
                    if (sc == null || sc.rootCanvas != menuCanvas) continue;
                }
                bool isInput = s.GetComponent<TMP_InputField>() != null ||
                               s.GetComponent<InputField>() != null;
                if (s.IsInteractable() || isInput) list[idx++] = s;
            }

            // If a popup/dialog is open on top, restrict list to only its items.
            // This prevents duplicate buttons (e.g. two "Back" buttons when Delete dialog appears).
            list = FilterToModal(list);

            System.Array.Sort(list, (a, b) =>
            {
                Vector3 pa = a.transform.position;
                Vector3 pb = b.transform.position;
                int yc = pb.y.CompareTo(pa.y);
                return yc != 0 ? yc : pa.x.CompareTo(pb.x);
            });

            // Deduplicate items with identical labels.
            // Keeps only the first occurrence when multiple buttons share the same text
            // (e.g. Incident Canvas phone-call choices that all read the same thing),
            // so the user navigates to it once rather than stepping through N identical copies.
            {
                var seenLabels = new System.Collections.Generic.HashSet<string>();
                int di = 0;
                for (int i = 0; i < list.Length; i++)
                {
                    string lbl = GetLabel(list[i].gameObject) ?? "";
                    if (lbl.Length > 0 && !seenLabels.Add(lbl)) continue;
                    list[di++] = list[i];
                }
                if (di < list.Length) System.Array.Resize(ref list, di);
            }

            // Try to keep virtual cursor on the same element after refresh
            Selectable preserve = (virtualIndex >= 0 && virtualIndex < virtualList.Length)
                ? virtualList[virtualIndex] : null;

            virtualList = list;

            if (preserve != null)
            {
                virtualIndex = -1;
                for (int i = 0; i < virtualList.Length; i++)
                    if (virtualList[i] == preserve) { virtualIndex = i; break; }
            }

            Log("REFRESH count=" + virtualList.Length
                + " | canvas=" + (menuCanvas?.name ?? "null")
                + " | sortOrder=" + (menuCanvas != null ? menuCanvas.sortingOrder.ToString() : "?")
                + " | unitySelected=" + (EventSystem.current?.currentSelectedGameObject?.name ?? "null"));
        }

        // Slider value tracking for change announcements
        private float lastSliderValue = float.NaN;

        // Debounce for "No items on screen" to avoid spamming during gameplay
        private float lastNoItemsTime = -999f;

        // ── Element reading ──────────────────────────────────────────────────

        private void AnnounceElement(GameObject go)
        {
            string label = GetLabel(go);
            string role  = GetRole(go);

            if (string.IsNullOrEmpty(label)) label = go.name;

            // Fix mislabeled buttons where the game's button text doesn't match its purpose
            if (go.name == "Start Game!") label = "Start Game";
            if (go.name == "DiscordSmall") label = "Discord";

            // Distinguish duplicate checkpoint options (Current save vs Earlier checkpoint)
            if (go.name == "Checkpoint Option(Clone)")
            {
                Transform t = go.transform.parent;
                while (t != null)
                {
                    if (t.name.Contains("Current Checkpoint")) { label = "Current save: " + label; break; }
                    if (t.name.Contains("Previous Checkpoint")) { label = "Earlier checkpoint: " + label; break; }
                    t = t.parent;
                }
            }

            string announcement = string.IsNullOrEmpty(role) ? label : label + ", " + role;

            // Add immediate context for critical navigation points.
            // We do this inline (no delay) because users navigate faster than any timed hint.
            bool isInputField = go.GetComponent<TMP_InputField>() != null ||
                                go.GetComponent<InputField>() != null;
            if (go == lastAutoSyncTarget)
            {
                if (go.name == "Contine Game")
                {
                    // After selecting a checkpoint, game returns here — tell user to press Enter
                    announcement += ". " + T("continue_hint");
                }
                else if (isInputField)
                {
                    // New Game screen: InputField is auto-focused — guide user to Start Game.
                    // Clear lastAutoSyncTarget so this long announcement only fires once,
                    // not every time the user cycles back to the field.
                    Transform t = go.transform.parent;
                    while (t != null)
                    {
                        if (t.name == "New Game Menu")
                        {
                            announcement = "New Game. Save name: " + label
                                + ". Navigate to Start Game button and press Enter to begin.";
                            lastAutoSyncTarget = null;
                            break;
                        }
                        t = t.parent;
                    }
                }
            }

            Speak(announcement);

            // Reset slider tracking when landing on a new element
            var sld = go.GetComponent<Slider>();
            lastSliderValue = sld != null ? sld.value : float.NaN;

            // Log what we're on and queue a description read for buttons
            bool isButton = go.GetComponent<Button>() != null;
            bool isInput  = go.GetComponent<TMP_InputField>() != null || go.GetComponent<InputField>() != null;

            Log("NAVIGATE go=" + go.name + " | label=" + label + " | role=" + (role ?? "none")
                + " | path=" + GetShortPath(go.transform));

            if (isButton && !isInput)
            {
                // Set Unity focus on the button so the game's description panel updates.
                // Skip this when an InputField currently holds focus — it would immediately
                // snap back and cause noisy ping-pong without actually updating any panel.
                var curSel = EventSystem.current.currentSelectedGameObject;
                bool inputHasFocus = curSel != null &&
                    (curSel.GetComponent<TMP_InputField>() != null ||
                     curSel.GetComponent<InputField>() != null);

                if (!inputHasFocus)
                    EventSystem.current.SetSelectedGameObject(go);

                if (descriptionCoroutine != null) StopCoroutine(descriptionCoroutine);
                descriptionCoroutine = StartCoroutine(ReadDescriptionDelayed(go));
            }

        }

        private string GetLabel(GameObject go)
        {
            bool isSlider = go.GetComponent<Slider>() != null;
            bool isToggle = go.GetComponent<Toggle>() != null;

            // Buttons use their own child text as the label (e.g. "Continue").
            // Sliders and toggles skip own children: sliders show a numeric value,
            // toggles show "On"/"Off" — neither is the real setting name.
            if (!isSlider && !isToggle)
            {
                string own = FindTextIn(go, excludeSubtree: null);
                if (own != null) return own;
            }

            // Fallback: walk up 2 parent levels for a sibling label.
            // Used by sliders and by elements that have no text of their own (e.g. some toggles).
            Transform parent = go.transform.parent;
            for (int level = 0; level < 2 && parent != null; level++, parent = parent.parent)
            {
                string found = FindTextIn(parent.gameObject, excludeSubtree: go);
                if (found != null) return found;
            }

            return null;
        }

        // Find the first non-empty text in 'root', skipping anything inside 'excludeSubtree'
        private string FindTextIn(GameObject root, GameObject excludeSubtree)
        {
            foreach (var t in root.GetComponentsInChildren<Text>(true))
            {
                if (excludeSubtree != null && t.transform.IsChildOf(excludeSubtree.transform)) continue;
                if (!string.IsNullOrWhiteSpace(t.text)) return DeduplicateRepeated(t.text.Trim());
            }
            foreach (var t in root.GetComponentsInChildren<TMP_Text>(true))
            {
                if (excludeSubtree != null && t.transform.IsChildOf(excludeSubtree.transform)) continue;
                if (!string.IsNullOrWhiteSpace(t.text)) return DeduplicateRepeated(t.text.Trim());
            }
            return null;
        }

        // Strip N-fold repetition of the same text that the game's localization system
        // sometimes produces by stacking locale variants in a single text element.
        // Handles newline-separated, no-separator, and single-char-separator cases:
        //   "No problem?\nNo problem?\nNo problem?" → "No problem?"
        //   "FooBarFooBar"                           → "FooBar"   (N=2, sep=0)
        //   "Foo Bar Foo Bar"                        → "Foo Bar"  (N=2, sep=1 space)
        //   `"A" "A" "A" "A"`                        → `"A"`     (N=4, sep=1 space)
        private static string DeduplicateRepeated(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;

            // Newline-separated stacking (most common with NFB localization)
            string[] lines = text.Split('\n');
            if (lines.Length > 1)
            {
                string first = lines[0].Trim();
                if (!string.IsNullOrEmpty(first))
                {
                    bool allSame = true;
                    foreach (var l in lines) if (l.Trim() != first) { allSame = false; break; }
                    if (allSame) return first;
                }
            }

            // Separator-aware repetition for N = 4, 3, 2 and sep_len = 0 or 1.
            // Largest N first so 4× reduces directly to 1× (not 4×→2× then 2×→1×).
            // sep_len=0: exact concatenation ("FooFoo")
            // sep_len=1: one separator char between each copy ("Foo Foo", `"A" "A"`)
            int len = text.Length;
            for (int n = 4; n >= 2; n--)
            {
                for (int sepLen = 0; sepLen <= 1; sepLen++)
                {
                    // total = n*partLen + (n-1)*sepLen  →  partLen = (total - (n-1)*sepLen) / n
                    int remainder = len - (n - 1) * sepLen;
                    if (remainder <= 0 || remainder % n != 0) continue;
                    int partLen = remainder / n;
                    if (partLen < 1) continue;

                    string part = text.Substring(0, partLen);
                    string sep  = sepLen > 0 ? text.Substring(partLen, sepLen) : "";

                    bool matched = true;
                    for (int i = 1; i < n && matched; i++)
                    {
                        int start = i * (partLen + sepLen);
                        if (start + partLen > len) { matched = false; break; }
                        if (text.Substring(start, partLen) != part) matched = false;
                        // Verify separator (all separators must be identical)
                        if (matched && sepLen > 0 && i < n - 1)
                        {
                            int sepStart = start + partLen;
                            if (sepStart + sepLen > len || text.Substring(sepStart, sepLen) != sep)
                                matched = false;
                        }
                    }
                    if (matched) return part.Trim();
                }
            }

            return text;
        }

        private string GetRole(GameObject go)
        {
            if (go.GetComponent<Button>() != null) return T("button");

            if (go.GetComponent<Toggle>() != null)
            {
                var t = go.GetComponent<Toggle>();
                return t.isOn ? "checkbox, checked" : "checkbox, unchecked";
            }

            if (go.GetComponent<Slider>() != null)
            {
                var s = go.GetComponent<Slider>();
                float range = s.maxValue - s.minValue;
                int pct = range > 0 ? Mathf.RoundToInt((s.value - s.minValue) / range * 100f) : 0;
                return "slider, " + pct + " percent. Use left and right arrows to adjust.";
            }

            if (go.GetComponent<InputField>() != null)
                return T("text_field");

            if (go.GetComponent<TMP_InputField>() != null)
                return T("text_field");

            return null;
        }

        // ── Button description reading ────────────────────────────────────────

        // Wait one frame (for description panel to update after SetSelectedGameObject),
        // then speak any description text found near the button — without interrupting
        // whatever NVDA is currently saying.
        private IEnumerator ReadDescriptionDelayed(GameObject target)
        {
            yield return null; // frame 1
            yield return null; // frame 2 — give UI panels time to update

            // Bail if the user has already moved to a different element
            if (virtualIndex < 0 || virtualIndex >= virtualList.Length) yield break;
            if (virtualList[virtualIndex].gameObject != target) yield break;

            string desc = GetNearbyDescription(target);
            if (string.IsNullOrEmpty(desc)) desc = GetHardcodedDescription(target);
            Log("DESCRIPTION for go=" + target.name + " | found=" + (desc ?? "NONE"));

            // Only speak if different from the last description read on this screen
            if (!string.IsNullOrEmpty(desc) && desc != lastDescriptionSpoken)
            {
                lastDescriptionSpoken = desc;
                SpeakNoInterrupt(desc);
            }
        }

        // Search for a description for a button.
        // First tries nearby (3 parent levels), then falls back to the whole active canvas.
        // Only returns substantial text (>= 80 chars) that is not inside a Selectable,
        // and that isn't just a repetition of the button's own label.
        private string GetNearbyDescription(GameObject go)
        {
            // Incident Canvas buttons: the auto-announcer already read the full story
            // and choices; scanning for a description here only produces garbled
            // localization-stacked text. Suppress entirely.
            for (var p = go.transform.parent; p != null; p = p.parent)
            {
                var c = p.GetComponent<Canvas>();
                if (c != null && c.name.IndexOf("Incident", StringComparison.OrdinalIgnoreCase) >= 0)
                    return null;
            }

            // Get this button's deduplicated label to use as a noise filter.
            // A candidate description is rejected if it is just the label repeated N times.
            string buttonLabel = DeduplicateRepeated(FindTextIn(go, null) ?? "");

            // Pass 1: proximity search (3 parent levels)
            Transform parent = go.transform.parent;
            for (int level = 0; level < 3 && parent != null; level++, parent = parent.parent)
            {
                foreach (var t in parent.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (t.transform.IsChildOf(go.transform)) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 80) continue;
                    if (IsLabelRepetition(text, buttonLabel)) continue;
                    return text;
                }
                foreach (var t in parent.GetComponentsInChildren<Text>(false))
                {
                    if (t.transform.IsChildOf(go.transform)) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 80) continue;
                    if (IsLabelRepetition(text, buttonLabel)) continue;
                    return text;
                }
            }

            // Pass 2: full canvas search (description panel may be far from buttons)
            var canvas = GetActiveMenuCanvas();
            if (canvas == null) return null;
            foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
            {
                if (t.transform.IsChildOf(go.transform)) continue;
                if (t.GetComponentInParent<Selectable>() != null) continue;
                string text = t.text?.Trim();
                if (string.IsNullOrEmpty(text) || text.Length < 80) continue;
                if (IsLabelRepetition(text, buttonLabel)) continue;
                return text;
            }
            foreach (var t in canvas.GetComponentsInChildren<Text>(false))
            {
                if (t.transform.IsChildOf(go.transform)) continue;
                if (t.GetComponentInParent<Selectable>() != null) continue;
                string text = t.text?.Trim();
                if (string.IsNullOrEmpty(text) || text.Length < 80) continue;
                if (IsLabelRepetition(text, buttonLabel)) continue;
                return text;
            }
            return null;
        }

        // Returns true if 'candidate' is just 'label' repeated N times (with any separator).
        // Used to discard localization-stacked text that's not a real description.
        private static bool IsLabelRepetition(string candidate, string label)
        {
            if (string.IsNullOrEmpty(label)) return false;
            // Quick: deduplicated form of the candidate equals the label
            string deduped = DeduplicateRepeated(candidate);
            if (string.Equals(deduped, label, StringComparison.OrdinalIgnoreCase)) return true;
            // Also reject if the candidate is almost entirely composed of the label text
            // (e.g. label appears ≥ 3 times in candidate)
            if (label.Length >= 10)
            {
                int count = 0;
                int idx = 0;
                while ((idx = candidate.IndexOf(label, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
                { count++; idx += label.Length; }
                if (count >= 3) return true;
            }
            return false;
        }

        // Returns a hardcoded description for game objects that have no in-game description text.
        private string GetHardcodedDescription(GameObject go)
        {
            // Second overwrite confirmation dialog — game asks twice before overwriting a save.
            Transform p = go.transform.parent;
            while (p != null)
            {
                if (p.name == "Load Checkpoint Overwrite Prompt")
                    return T("second_confirm");
                p = p.parent;
            }

            switch (go.name)
            {
                case "Campaign":
                    return "The main campaign. Play through the full story of Not For Broadcast as a TV broadcaster making choices that shape the world around you.";
                case "Telethon":
                    return "The Telethon. A special broadcast event where you host a live charity fundraiser with unique telethon mechanics on top of regular broadcasting.";
                case "Spooky":
                    return "Live and Spooky. A Halloween themed special broadcast full of spooky surprises and seasonal chaos.";
                case "BOYL":
                    return "Bits of Your Life. A personal documentary style special broadcast episode.";
                case "Timeloop":
                    return "The Timeloop. A mysterious story where you keep repeating the same broadcast and must figure out how to break the cycle.";
                case "Custom":
                    return "Custom difficulty. Individually adjust viewer patience, broadcast mechanics, and rating requirements to create your own level of challenge.";
                default:
                    return null;
            }
        }

        // ── Headline / news scanner ───────────────────────────────────────────

        // Scans for news headlines, story choices, and broadcast segment text.
        // Runs every 0.4 seconds (faster than the tip scanner) and reads new text
        // immediately without waiting for navigation to stop. This lets the player
        // hear headlines as they appear and make decisions in time.
        private IEnumerator ScanForHeadlinesCoroutine()
        {
            yield return new WaitForSeconds(0.6f); // initial grace period
            while (true)
            {
                ScanSubtitleSpeaker();    // always runs — identifies who is speaking and on which camera
                ScanForIncidentScreen(); // always runs — auto-announces day story text + choices
                ScanForRushesRoom();     // always runs — announces stats after Dave's intro
                ScanForCallsMachine();       // always runs — announces incoming calls during broadcast
                ScanForTelephone();          // always runs — announces incoming home phone (Telephone)
                ScanForActionableSwitch();   // always runs — announces off switches needing attention
                ScanForHeadlines();
                yield return new WaitForSeconds(0.4f);
            }
        }

        private void ScanForHeadlines()
        {
            // Pause while any screen-space menu is showing — prevents reading background
            // game content (WorldSpace prompts, day titles) during menu transitions,
            // including the brief window after UNITY_SEL→null when virtualList is empty.
            if (HasVisibleScreenSpaceMenu()) return;

            // Check for the pre-broadcast headline list screen (reads from ScriptableObject data).
            if (ScanForHeadlineScreen()) return;

            // Check for A/B headline choice buttons first — announces them as a pair so the
            // player knows which text maps to which choice before pressing A or B.
            if (ScanForHeadlineChoices()) return;

            // Keywords that suggest a panel contains news/story/action content
            string[] headlineContainerKeywords = {
                "Headline", "News", "Story", "Choice", "Segment", "Ticker",
                "Article", "Brief", "Report", "Item", "Call", "Phone",
                "Notification", "Alert", "Prompt", "Action", "Event"
            };

            foreach (var canvas in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!canvas.gameObject.activeInHierarchy) continue;
                if (canvas != canvas.rootCanvas) continue;

                // Check canvas name and direct children for headline-y container names
                bool isHeadlineCanvas = false;
                foreach (var kw in headlineContainerKeywords)
                    if (canvas.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                    { isHeadlineCanvas = true; break; }

                if (!isHeadlineCanvas)
                {
                    foreach (Transform child in canvas.transform)
                    {
                        foreach (var kw in headlineContainerKeywords)
                            if (child.name.IndexOf(kw, StringComparison.OrdinalIgnoreCase) >= 0)
                            { isHeadlineCanvas = true; break; }
                        if (isHeadlineCanvas) break;
                    }
                }
                // Always scan WorldSpace canvases — they're in the broadcast room (headline
                // cards, story text, countdown) and won't match keyword names.
                if (!isHeadlineCanvas && canvas.renderMode != RenderMode.WorldSpace) continue;

                foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (IsNoiseText(text)) { spokenHeadlines.Add(text); continue; }
                    // Subtitle text is heard as game audio; suppress NVDA reading it
                    // over the top (e.g. when streaming with subtitles on).
                    bool isSubtitle = false;
                    for (Transform sp = t.transform.parent; sp != null; sp = sp.parent)
                        if (sp.name.IndexOf("subtitle", StringComparison.OrdinalIgnoreCase) >= 0)
                        { isSubtitle = true; break; }
                    if (isSubtitle) { spokenHeadlines.Add(text); continue; }
                    // Skip dialogue ("Name: text") — game voice-over already reads these.
                    if (IsDialogueText(text)) { spokenHeadlines.Add(text); continue; }
                    // Skip text starting mid-sentence (lowercase) — it's running narration.
                    if (char.IsLower(text[0])) { spokenHeadlines.Add(text); continue; }
                    if (spokenHeadlines.Contains(text) || spokenTips.Contains(text)) continue;

                    Log("HEADLINE: " + text.Substring(0, Math.Min(text.Length, 120))
                        + " | go=" + t.gameObject.name + " | path=" + GetShortPath(t.transform));
                    spokenHeadlines.Add(text);
                    spokenTips.Add(text); // prevent tip scanner from re-reading it

                    // Track if this text lives in a clickable context (phone, prompt, etc.)
                    TrackClickableContext(t.gameObject, text);

                    // If on a WorldSpace canvas, save as the hover target so Enter can
                    // interact with it (the WorldSpace text is positioned at the phone's
                    // 3D location, giving Strategy 3 a direct aim point).
                    if (canvas.renderMode == RenderMode.WorldSpace)
                        lastHoveredUIObject = t.gameObject;

                    Speak(text);
                    return;
                }
                foreach (var t in canvas.GetComponentsInChildren<Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (IsNoiseText(text)) { spokenHeadlines.Add(text); continue; }
                    bool isSubtitle2 = false;
                    for (Transform sp = t.transform.parent; sp != null; sp = sp.parent)
                        if (sp.name.IndexOf("subtitle", StringComparison.OrdinalIgnoreCase) >= 0)
                        { isSubtitle2 = true; break; }
                    if (isSubtitle2) { spokenHeadlines.Add(text); continue; }
                    if (IsDialogueText(text)) { spokenHeadlines.Add(text); continue; }
                    if (char.IsLower(text[0])) { spokenHeadlines.Add(text); continue; }
                    if (spokenHeadlines.Contains(text) || spokenTips.Contains(text)) continue;

                    Log("HEADLINE: " + text.Substring(0, Math.Min(text.Length, 120))
                        + " | go=" + t.gameObject.name + " | path=" + GetShortPath(t.transform));
                    spokenHeadlines.Add(text);
                    spokenTips.Add(text);
                    TrackClickableContext(t.gameObject, text);

                    if (canvas.renderMode == RenderMode.WorldSpace)
                        lastHoveredUIObject = t.gameObject;

                    Speak(text);
                    return;
                }
            }
        }

        // If the text component's parent chain has a clickable handler (Button, EventTrigger),
        // store it as the last clickable world object so Enter can activate it.
        private void TrackClickableContext(GameObject textGo, string text)
        {
            Transform t = textGo.transform;
            for (int d = 0; d < 5 && t != null; d++, t = t.parent)
            {
                if (t.GetComponent<Button>() != null ||
                    t.GetComponent<EventTrigger>() != null)
                {
                    lastClickableWorldObject = t.gameObject;
                    Log("CLICKABLE_TRACKED: " + t.name + " for text=" + text);
                    return;
                }
            }
        }

        // ── Subtitle speaker tracker ──────────────────────────────────────────
        // Watches the subtitle canvas for speaker changes ("Julia: ...").
        // When a new speaker is detected, tries to identify their camera:
        //   1. Check lastCameraAssignments (works when VideoName includes the person name,
        //      e.g. "Jeremy" for the interview scene).
        //   2. Check cameraClipSourceNames (raw VideoClip asset names, which may include
        //      person names even when VideoInfo.VideoName is generic like "Studio").
        //   3. Fallback: "[Name] speaking." so the player at least knows who to listen to.
        private void ScanSubtitleSpeaker()
        {
            foreach (var canvas in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!canvas.gameObject.activeInHierarchy) continue;
                if (canvas.name.IndexOf("Subtitle", StringComparison.OrdinalIgnoreCase) < 0) continue;

                string speaker = null;
                foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text)) continue;
                    int ci = text.IndexOf(": ");
                    if (ci < 2 || ci > 25) continue;
                    string prefix = text.Substring(0, ci);
                    // Speaker name must be one word of letters only
                    bool ok = true;
                    foreach (char c in prefix) if (!char.IsLetter(c) && c != '-' && c != '\'') { ok = false; break; }
                    if (!ok || prefix.Contains(" ")) continue;
                    speaker = prefix;
                    break;
                }

                if (speaker == null)
                {
                    lastSubtitleSpeaker = null;
                    return;
                }
                if (speaker == lastSubtitleSpeaker) return; // no change
                lastSubtitleSpeaker = speaker;

                // Try to find which camera shows this person.
                int speakerCam = -1;

                // Pass 1: camera assignment already encodes the name (interview-style shots)
                for (int i = 1; i <= 4; i++)
                {
                    string a = lastCameraAssignments[i];
                    if (!string.IsNullOrEmpty(a) && a.IndexOf(speaker, StringComparison.OrdinalIgnoreCase) >= 0)
                    { speakerCam = i; break; }
                }

                // Pass 2: raw VideoClip source names (may include person names even when
                // VideoInfo.VideoName is a generic "Studio" label for wide shots)
                if (speakerCam < 0)
                {
                    for (int i = 1; i <= 4; i++)
                    {
                        string src = cameraClipSourceNames[i];
                        if (!string.IsNullOrEmpty(src) && src.IndexOf(speaker, StringComparison.OrdinalIgnoreCase) >= 0)
                        { speakerCam = i; break; }
                    }
                }

                if (speakerCam < 0) return; // don't announce speaker without camera placement

                string msg = speaker + ", camera " + speakerCam + ".";
                Log("SUBTITLE_SPEAKER: " + msg);
                Speak(msg);
                return;
            }
            // Subtitle canvas not present — reset so we re-announce next time it appears.
            lastSubtitleSpeaker = null;
        }

        // ── Headline screen detection ──────────────────────────────────────────
        // Reads the day's headline list directly from HeadlineDefinitionListComponent
        // (a ScriptableObject-backed MonoBehaviour) and announces them once so the
        // player knows all the stories before the broadcast begins.
        // Returns true while the screen is active so the TMP scanner doesn't also fire.
        private bool ScanForHeadlineScreen()
        {
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            // Find the HeadlineDefinitionListComponent MonoBehaviour in the scene.
            // Use Resources.FindObjectsOfTypeAll so inactive GameObjects are included.
            MonoBehaviour hdlc = null;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb != null && mb.GetType().Name == "HeadlineDefinitionListComponent")
                { hdlc = mb; break; }
            }

            // Only announce while the headline screen is actually visible.
            if (hdlc == null)
            { headlineScreenAnnounced = false; return false; }
            if (!hdlc.gameObject.activeInHierarchy)
            {
                if (!headlineScreenAnnounced)
                    Log("HDLC_FOUND_INACTIVE: go=" + hdlc.gameObject.name + " active=" + hdlc.gameObject.activeSelf + " parentActive=" + (hdlc.transform.parent?.gameObject.activeInHierarchy.ToString() ?? "null"));
                headlineScreenAnnounced = false;
                return false;
            }
            if (headlineScreenAnnounced) return true;
            Log("HDLC_ACTIVE: go=" + hdlc.gameObject.name);
            headlineScreenAnnounced = true;

            var defsField = hdlc.GetType().GetField("m_HeadlineDefinitions", bf);
            var defs = defsField?.GetValue(hdlc) as System.Collections.IList;
            if (defs == null || defs.Count == 0) return true;

            var sb = new System.Text.StringBuilder("Headlines: ");
            int count = 0;
            foreach (var def in defs)
            {
                if (def == null) continue;
                string label = null;

                // Try m_BriefDescription first.
                var briefField = def.GetType().GetField("m_BriefDescription", bf);
                label = briefField?.GetValue(def) as string;

                // Fallback: HeadlineDefinition.m_FixedSet.m_DisplayName
                if (string.IsNullOrEmpty(label))
                {
                    var fixedSetField = def.GetType().GetField("m_FixedSet", bf);
                    object fixedSet = fixedSetField?.GetValue(def);
                    if (fixedSet != null)
                    {
                        var dnField = fixedSet.GetType().GetField("m_DisplayName", bf);
                        label = dnField?.GetValue(fixedSet) as string;
                    }
                }

                // Fallback: first HeadlineSetOption.m_HeadlineSet.m_DisplayName
                if (string.IsNullOrEmpty(label))
                {
                    var optsField = def.GetType().GetField("m_HeadlineSetOptions", bf);
                    var opts = optsField?.GetValue(def) as System.Collections.IList;
                    if (opts != null && opts.Count > 0 && opts[0] != null)
                    {
                        var setField = opts[0].GetType().GetField("m_HeadlineSet", bf);
                        object headlineSet = setField?.GetValue(opts[0]);
                        if (headlineSet != null)
                        {
                            var dnField = headlineSet.GetType().GetField("m_DisplayName", bf);
                            label = dnField?.GetValue(headlineSet) as string;
                        }
                    }
                }

                if (string.IsNullOrEmpty(label)) continue;
                if (count > 0) sb.Append(", ");
                sb.Append(label.Trim());
                count++;
            }

            if (count > 0)
            {
                sb.Append(".");
                string msg = sb.ToString();
                Log("HEADLINE_SCREEN: " + msg);
                Speak(msg);
            }
            return true;
        }

        // ── Rushes room statistics announcer ──────────────────────────────────
        // Fires once per rushes room entry, after Dave's intro SRT has cleared.
        // Reads all visible non-button, non-subtitle TMP_Text so the player hears
        // statistics and progress info without needing to navigate to them.
        private void ScanForRushesRoom()
        {
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            // Locate the active RushesRoomController.
            MonoBehaviour rushCtrl = null;
            foreach (var mb in FindObjectsOfType<MonoBehaviour>())
            {
                if (mb != null && mb.GetType().Name == "RushesRoomController"
                    && mb.gameObject.activeInHierarchy)
                { rushCtrl = mb; break; }
            }

            if (rushCtrl == null)
            {
                // Left the rushes room — reset so it fires again next entry.
                rushesRoomAnnounced = false;
                rushesIntroWasSeen  = false;
                rushesRoomFoundAt   = -1f;
                return;
            }
            if (rushesRoomAnnounced) return;

            float now = Time.realtimeSinceStartup;
            if (rushesRoomFoundAt < 0f) rushesRoomFoundAt = now;

            // Check whether Dave's intro SRT is currently active.
            var srtReaderField = rushCtrl.GetType().GetField("m_RushesSRTDataReader", bf);
            object srtReader   = srtReaderField?.GetValue(rushCtrl);
            if (srtReader != null)
            {
                var currTF = srtReader.GetType().GetField("m_CurrentSubtitleText", bf);
                string cur = currTF?.GetValue(srtReader) as string;
                if (!string.IsNullOrEmpty(cur))
                {
                    rushesIntroWasSeen = true;
                    return; // Dave is still talking
                }
            }

            // If we've never seen intro text and we've only just arrived, wait a
            // moment for the intro SRT to start (it may not have loaded yet).
            if (!rushesIntroWasSeen && (now - rushesRoomFoundAt) < 2f) return;

            // Intro is done (or absent). Mark announced and read visible stats text.
            rushesRoomAnnounced = true;

            var parts = new System.Collections.Generic.List<string>();
            foreach (var canvas in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!canvas.gameObject.activeInHierarchy) continue;
                if (canvas.renderMode == RenderMode.WorldSpace) continue;
                if (canvas.name.IndexOf("Subtitle", StringComparison.OrdinalIgnoreCase) >= 0) continue;

                foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    // Skip text on or inside an interactive control (button labels etc.)
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    // Skip subtitle parents
                    bool isSub = false;
                    for (Transform p = t.transform.parent; p != null; p = p.parent)
                        if (p.name.IndexOf("Subtitle", StringComparison.OrdinalIgnoreCase) >= 0)
                        { isSub = true; break; }
                    if (isSub) continue;

                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 3) continue;
                    if (IsNoiseText(text)) continue;
                    // Skip pure dialogue lines — they're audio, not stats
                    if (IsDialogueText(text)) continue;
                    if (parts.Contains(text)) continue;
                    parts.Add(text);
                }
            }

            if (parts.Count > 0)
            {
                string msg = string.Join(". ", parts.ToArray()) + ".";
                Log("RUSHES_STATS: " + msg);
                Speak(msg);
            }
            else
            {
                Log("RUSHES_STATS: nothing found");
            }
        }

        // ── Calls machine (phone) scanner ────────────────────────────────────
        //
        // During broadcast the player can receive calls from guests on the phone
        // lines. CallsMachineButton._flashingActive == true signals an incoming call.
        // The caller's name comes from CallsMachine._characterNameText (TextMesh).
        // We announce once per new caller and track the button so Enter can answer.
        // Answering uses direct reflection invocation of _onPressed (same pattern as
        // ToggleHoveredSwitch calling SwitchOn/SwitchOff — no SendMessage, no
        // mouse-state checks).
        private void ScanForCallsMachine()
        {
            // ── Find / re-validate the CallsMachine ──────────────────────────
            if (_callsMachine == null || !_callsMachine.gameObject.activeInHierarchy)
            {
                _callsMachine = null;
                foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb != null && mb.GetType().Name == "CallsMachine"
                        && mb.gameObject.activeInHierarchy)
                    { _callsMachine = mb; break; }
                }
                if (_callsMachine != null)
                    Log("CALLS_FOUND: " + _callsMachine.gameObject.name);
            }

            if (_callsMachine == null) { _lastCallsAnnouncedName = null; _flashingCallsButton = null; return; }

            // ── Find the first flashing (incoming-call) button ───────────────
            var buttonsField = _callsMachine.GetType().GetField("_buttons", _bf);
            var buttonsList  = buttonsField?.GetValue(_callsMachine) as System.Collections.IList;
            if (buttonsList == null) { Log("CALLS_DIAG: _buttons null/not IList"); return; }

            MonoBehaviour flashingBtn = null;
            for (int i = 0; i < buttonsList.Count; i++)
            {
                var btn = buttonsList[i] as MonoBehaviour;
                if (btn == null || !btn.gameObject.activeInHierarchy) continue;
                var flashField = btn.GetType().GetField("_flashingActive", _bf);
                if (flashField != null && (bool)flashField.GetValue(btn))
                { flashingBtn = btn; break; }
            }

            if (flashingBtn == null)
            {
                _lastCallsAnnouncedName = null;
                _flashingCallsButton    = null;
                return;
            }

            // ── Read caller name ─────────────────────────────────────────────
            // Primary: _characterNameText (TextMesh) — what the LCD displays
            string callerName = null;
            var nameField = _callsMachine.GetType().GetField("_characterNameText", _bf);
            var textMesh  = nameField?.GetValue(_callsMachine);
            if (textMesh != null)
                callerName = (textMesh.GetType().GetProperty("text")?.GetValue(textMesh, null) as string)?.Trim();

            // Fallback: _characterDisplayNames list indexed by button._index
            if (string.IsNullOrWhiteSpace(callerName))
            {
                var idxField = flashingBtn.GetType().GetField("_index", _bf);
                int btnIdx   = idxField != null ? (int)idxField.GetValue(flashingBtn) : -1;
                var namesField = _callsMachine.GetType().GetField("_characterDisplayNames", _bf);
                var namesList  = namesField?.GetValue(_callsMachine) as System.Collections.IList;
                if (namesList != null && btnIdx >= 0 && btnIdx < namesList.Count)
                    callerName = namesList[btnIdx] as string;
            }

            callerName = string.IsNullOrWhiteSpace(callerName) ? "unknown" : callerName;

            // ── Announce once per new caller ─────────────────────────────────
            _flashingCallsButton = flashingBtn;
            if (callerName != _lastCallsAnnouncedName)
            {
                _lastCallsAnnouncedName = callerName;
                Log("CALL_INCOMING: " + callerName);
                Speak("Incoming call from " + callerName + ". Press Enter to answer.");
            }
        }

        // Answers the tracked incoming call using direct reflection — same pattern
        // as ToggleHoveredSwitch, no SendMessage, no mouse-state dependency.
        private void AnswerIncomingCall()
        {
            var btn = _flashingCallsButton;
            Log("CALL_ANSWER: " + (btn != null ? btn.name : "null"));
            _flashingCallsButton    = null;
            _lastCallsAnnouncedName = null;
            if (btn == null || !btn.gameObject.activeInHierarchy) return;
            try
            {
                // Step 1: invoke the _onPressed Action delegate directly.
                // This is what the machine subscribed to — no input-state checks.
                var onPressedAction = btn.GetType().GetField("_onPressed", _bf)?.GetValue(btn) as System.Action;
                if (onPressedAction != null)
                {
                    onPressedAction.Invoke();
                    Log("CALL_ANSWER: _onPressed invoked");
                    Speak("Answered.");
                    return;
                }

                // Step 2: call OnPressed() method directly via reflection.
                var onPressedMethod = btn.GetType().GetMethod("OnPressed", _bf);
                if (onPressedMethod != null)
                {
                    onPressedMethod.Invoke(btn, null);
                    Log("CALL_ANSWER: OnPressed() invoked");
                    Speak("Answered.");
                    return;
                }

                // Step 3: call SelectButton on the machine directly.
                if (_callsMachine != null)
                {
                    var selM = _callsMachine.GetType().GetMethod("SelectButton", _bf);
                    if (selM != null)
                    {
                        selM.Invoke(_callsMachine, new object[] { btn, true });
                        Log("CALL_ANSWER: SelectButton invoked");
                        Speak("Answered.");
                        return;
                    }
                }

                Log("CALL_ANSWER: no invocation path found");
            }
            catch (Exception ex) { Log("CALL_ANSWER_ERR: " + ex.Message); }
        }

        // ── Home phone (Telephone) scanner ───────────────────────────────────
        //
        // The home phone uses TutorialController.myPhone (Telephone).
        // Telephone.ForceClickAnswerButton() is the confirmed working method —
        // it's the same path the TutorialController uses to script phone answering.
        // Telephone.isRinging (bool) detects an incoming call.
        private void ScanForTelephone()
        {
            if (_telephone == null || !_telephone.gameObject.activeInHierarchy)
            {
                _telephone = null;
                foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb != null && mb.GetType().Name == "Telephone"
                        && mb.gameObject.activeInHierarchy)
                    { _telephone = mb; Log("TEL_FOUND: " + mb.gameObject.name); break; }
                }
            }

            if (_telephone == null) { _telephoneRingingAnnounced = false; return; }

            var isRingingField = _telephone.GetType().GetField("isRinging", _bf);
            bool ringing = isRingingField != null && (bool)isRingingField.GetValue(_telephone);

            if (!ringing) { _telephoneRingingAnnounced = false; return; }

            if (!_telephoneRingingAnnounced)
            {
                _telephoneRingingAnnounced = true;
                Log("TEL_RINGING");
                Speak("Phone ringing. Press Enter to answer.");
            }
        }

        // Answers the home phone using Telephone.ForceClickAnswerButton() —
        // the same method TutorialController uses, confirmed working.
        private void AnswerTelephone()
        {
            Log("TEL_ANSWER: " + (_telephone != null ? _telephone.name : "null"));
            _telephoneRingingAnnounced = false;
            if (_telephone == null || !_telephone.gameObject.activeInHierarchy) return;
            try
            {
                var m = _telephone.GetType().GetMethod("ForceClickAnswerButton", _bf);
                if (m != null)
                {
                    m.Invoke(_telephone, null);
                    Log("TEL_ANSWER: ForceClickAnswerButton invoked");
                    Speak("Answered.");
                }
                else Log("TEL_ANSWER: ForceClickAnswerButton not found");
            }
            catch (Exception ex) { Log("TEL_ANSWER_ERR: " + ex.Message); }
        }

        // ── Actionable switch scanner ─────────────────────────────────────────
        //
        // Finds all PossessableSwitch, MasterTripSwitch, and Switch instances that
        // are currently OFF. Announces them one at a time — after the player turns
        // one on, the next scan picks up the next off switch automatically.
        // No camera aiming required — same pattern as ScanForTelephone.
        private static readonly string[] _switchTypeNames =
            { "Switch", "FanSwitch", "PossessableSwitch" };

        private void ScanForActionableSwitch()
        {
            // Suppress on main menu — the living-room set has decorative switches.
            if (GameObject.Find("Updated Main Menu Living Room") != null) return;

            // Cooldown after activation: the game may take a moment to update the
            // switch state, so don't re-scan for 4 seconds after turning one on.
            if (Time.realtimeSinceStartup - _switchActivatedAt < 0.6f) return;

            // Re-validate cached switch — clear it when it's been turned on.
            if (_actionableSwitch != null
                && (!_actionableSwitch.gameObject.activeInHierarchy || GetSwitchIsOn(_actionableSwitch)))
            {
                _actionableSwitch          = null;
                _actionableSwitchAnnounced = false;
            }

            if (_actionableSwitch == null)
            {
                // Gather ALL off switches so we can count them.
                var offSwitches = new System.Collections.Generic.List<MonoBehaviour>();
                foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb == null || !mb.gameObject.activeInHierarchy) continue;
                    string tn = mb.GetType().Name;
                    bool isSwitch = false;
                    foreach (var stn in _switchTypeNames) if (tn == stn) { isSwitch = true; break; }
                    if (!isSwitch) continue;
                    if (_activatedSwitchIds.Contains(mb.GetInstanceID())) continue;
                    if (GetSwitchIsOn(mb)) continue;
                    offSwitches.Add(mb);
                }

                if (offSwitches.Count == 0) return;

                _actionableSwitch          = offSwitches[0];
                _actionableSwitchAnnounced = false;

                if (!_actionableSwitchAnnounced)
                {
                    _actionableSwitchAnnounced = true;
                    string label = GetSwitchLabel(_actionableSwitch);
                    Log("SWITCH_NEEDS_ON: " + label);
                    Speak(label + ", off.");
                }
                return;
            }

            // Already have a cached switch — just re-announce if needed.
            if (!_actionableSwitchAnnounced)
            {
                _actionableSwitchAnnounced = true;
                string label = GetSwitchLabel(_actionableSwitch);
                Log("SWITCH_NEEDS_ON: " + label);
                Speak(label + ", off.");
            }
        }

        private void ActivateActionableSwitch()
        {
            var sw = _actionableSwitch;
            Log("SWITCH_ACTIVATE: " + (sw != null ? sw.gameObject.name : "null"));
            _actionableSwitch          = null;
            _actionableSwitchAnnounced = false;
            _switchActivatedAt         = Time.realtimeSinceStartup;
            if (sw == null || !sw.gameObject.activeInHierarchy) return;
            _activatedSwitchIds.Add(sw.GetInstanceID());
            try
            {
                string label = GetSwitchLabel(sw);
                string tn    = sw.GetType().Name;

                if (tn == "Switch")
                {
                    var onMD = sw.GetType().GetMethod("OnMouseDown", _bf);
                    if (onMD != null) { onMD.Invoke(sw, null); Log("SWITCH_ACTIVATE: OnMouseDown on Switch"); Speak(label + ", on."); return; }
                }
                if (tn == "FanSwitch")
                {
                    var m = sw.GetType().GetMethod("SwitchOn", _bf);
                    if (m != null) { m.Invoke(sw, null); Log("SWITCH_ACTIVATE: SwitchOn() on FanSwitch"); Speak(label + ", on."); return; }
                }
                var switchOn = sw.GetType().GetMethod("SwitchOn", _bf);
                if (switchOn != null)
                {
                    if (switchOn.GetParameters().Length == 0) switchOn.Invoke(sw, null);
                    else switchOn.Invoke(sw, new object[] { true });
                    Log("SWITCH_ACTIVATE: SwitchOn on " + tn);
                    Speak(label + ", on.");
                    return;
                }
                sw.gameObject.SendMessage("SwitchOn", true, SendMessageOptions.DontRequireReceiver);
                Log("SWITCH_ACTIVATE: SendMessage SwitchOn(true)");
                Speak(label + ", on.");
            }
            catch (Exception ex) { Log("SWITCH_ACTIVATE_ERR: " + ex.Message); }
        }

        // ── Incident screen auto-announcer ────────────────────────────────────
        //
        // Reads directly from IncidentController via reflection:
        //   m_IncidentTitle — "Day N: Incident Title" Text component
        //   m_BodyText      — layout-ghost Text; populated with full body before the
        //                     typewriter animation starts (no incremental loading race)
        //   m_ChoiceText[]  — legacy Text[] for each choice button label
        //
        // KEY GUARD: only fires when our own virtual navigation list already contains
        // elements from the Incident Canvas. This prevents false announcements during
        // scene loading, when the IncidentController briefly holds stale data from the
        // previous session before the correct save-state is restored.
        private void ScanForIncidentScreen()
        {
            // ── Guard: Incident Canvas must already be the active navigation canvas ──
            // virtualList is populated by RefreshList() whenever a screen-space menu
            // becomes active. If no element in the list belongs to an Incident Canvas,
            // we are still on a different screen (or still loading).
            bool incidentIsFocused = false;
            foreach (var sel in virtualList)
            {
                if (sel?.gameObject == null) continue;
                for (var p = sel.gameObject.transform; p != null; p = p.parent)
                {
                    var c = p.GetComponent<Canvas>();
                    if (c != null && c.name.IndexOf("Incident", StringComparison.OrdinalIgnoreCase) >= 0)
                    { incidentIsFocused = true; break; }
                }
                if (incidentIsFocused) break;
            }
            if (!incidentIsFocused)
            {
                // Canvas not focused — reset so we re-announce on next entry.
                lastIncidentNarrativeHash = null;
                lastIncidentTitle         = null;
                _incidentController       = null;
                return;
            }

            // ── Find IncidentController — cached after first discovery ──
            if (_incidentController == null)
            {
                foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb != null && mb.GetType().Name == "IncidentController"
                        && mb.gameObject.activeInHierarchy)
                    { _incidentController = mb; break; }
                }
            }
            if (_incidentController == null) return;
            var incCtrl = _incidentController;

            // ── Read title and body via reflection ──
            string title = ReadTextField(incCtrl, "m_IncidentTitle");
            string body  = ReadTextField(incCtrl, "m_BodyText");
            // Do NOT fall back to m_BodyTextVisual — it retains stale typewriter text
            // from the previous step and produces wrong announcements after a step change.

            if (string.IsNullOrEmpty(title)) return;

            // ── Hash on title + m_CurrentIncidentStep identity ──
            // m_CurrentIncidentStep only changes when the game advances to a new story step,
            // not when the user navigates between button groups.
            var stepField = incCtrl.GetType().GetField("m_CurrentIncidentStep", _bf);
            int stepId    = stepField?.GetValue(incCtrl)?.GetHashCode() ?? 0;
            string hash   = title.GetHashCode() + ":" + stepId;

            // Only announce steps that have body text — choices are NOT announced here.
            // The user navigates to choices manually with arrow keys; NVDA reads them on focus.
            if (string.IsNullOrEmpty(body)) return;

            if (hash == lastIncidentNarrativeHash) return;
            lastIncidentNarrativeHash = hash;
            // New step — unlock navigation list so MoveVirtual refreshes choices.
            _incidentMergedList = null;

            // ── Announce title (once per day/incident) + body text ──
            var sb = new System.Text.StringBuilder();
            if (title != lastIncidentTitle)
            {
                sb.Append(title).Append(". ");
                lastIncidentTitle = title;
            }
            sb.Append(body).Append(".");

            string msg = sb.ToString();
            Log("INCIDENT_SCREEN: " + msg);
            Speak(msg);
        }

        // Read the .text property of a UnityEngine.UI.Text field on a MonoBehaviour.
        private string ReadTextField(MonoBehaviour mb, string fieldName)
        {
            var field = mb.GetType().GetField(fieldName, _bf);
            if (field == null) return "";
            var comp = field.GetValue(mb) as Component;
            if (comp == null) return "";
            var textProp = comp.GetType().GetProperty("text", _bf);
            return (textProp?.GetValue(comp, null) as string ?? "").Trim();
        }

        // ── Headline A/B choice detection ─────────────────────────────────────
        //
        // NFB story choices appear as two on-screen buttons labelled "A" and "B".
        // When both are visible we announce them as a pair BEFORE the normal headline
        // scanner runs, so the player knows what each choice says before pressing A or B.
        //
        // Returns true when A/B buttons are present (suppresses normal headline scan so
        // the individual choice texts are not re-spoken without their choice labels).

        private bool ScanForHeadlineChoices()
        {
            // Path 1: UI buttons labelled "A" / "B" on screen — announce immediately.
            var btnA = FindSingleLetterButton("A");
            var btnB = FindSingleLetterButton("B");
            if (btnA != null && btnB != null)
            {
                string textA = GetChoiceContextText(btnA);
                string textB = GetChoiceContextText(btnB);
                if (string.IsNullOrEmpty(textA) && string.IsNullOrEmpty(textB))
                    GetHeadlineChoiceDescriptions(out textA, out textB);
                if (string.IsNullOrEmpty(textA) && string.IsNullOrEmpty(textB))
                { float _ign; GetChoiceDescriptionsByClipName(cameraClipSourceNames[3], cameraClipSourceNames[4],
                                                    out textA, out textB, out _ign); }
                if (!string.IsNullOrEmpty(textA) || !string.IsNullOrEmpty(textB))
                {
                    if (string.IsNullOrEmpty(textA)) textA = "A";
                    if (string.IsNullOrEmpty(textB)) textB = "B";
                    AnnounceChoices(textA, textB);
                    return true;
                }
            }

            // Path 2: broadcast room — cam 3+4 carry choice clips.
            // Queue a timed announcement using m_ShowChoicesAtSeconds from the HeadlineSet
            // so NVDA speaks exactly when the choice UI appears, not when clips first load.
            string clip3 = cameraClipSourceNames[3];
            string clip4 = cameraClipSourceNames[4];
            string clipKey = (clip3 ?? "") + "|" + (clip4 ?? "");
            if (!string.IsNullOrEmpty(clip3) || !string.IsNullOrEmpty(clip4))
            {
                if (clipKey != _pendingChoiceClipKey)
                {
                    // New clips loaded — look up descriptions and schedule announcement.
                    _pendingChoiceClipKey = clipKey;
                    _pendingChoiceA = null; _pendingChoiceB = null; _pendingChoiceAt = 0f;
                    string dA, dB; float showAt;
                    GetChoiceDescriptionsByClipName(clip3, clip4, out dA, out dB, out showAt);
                    if (!string.IsNullOrEmpty(dA) || !string.IsNullOrEmpty(dB))
                    {
                        _pendingChoiceA = dA; _pendingChoiceB = dB;
                        _pendingChoiceAt = Time.realtimeSinceStartup + showAt;
                        Log("HEADLINE_PENDING: A=" + (dA ?? "null") + " B=" + (dB ?? "null")
                            + " showAt=" + showAt + "s");
                    }
                }
                // Fire when the timer is reached.
                if (_pendingChoiceA != null && Time.realtimeSinceStartup >= _pendingChoiceAt)
                {
                    string a = _pendingChoiceA, b = _pendingChoiceB;
                    _pendingChoiceA = null; _pendingChoiceB = null; // fire once
                    if (string.IsNullOrEmpty(a)) a = "A";
                    if (string.IsNullOrEmpty(b)) b = "B";
                    AnnounceChoices(a, b);
                    return true;
                }
                // While pending, suppress normal canvas scan so partial text isn't read.
                if (_pendingChoiceA != null) return true;
            }

            return false;
        }

        private void AnnounceChoices(string textA, string textB)
        {
            string choiceKey = "CHOICE_A:" + textA + "_B:" + textB;
            if (spokenHeadlines.Contains(choiceKey)) return;
            spokenHeadlines.Add(choiceKey);
            spokenHeadlines.Add(textA); spokenHeadlines.Add(textB);
            spokenTips.Add(textA); spokenTips.Add(textB);
            string announcement = "A: " + textA + ". B: " + textB + ".";
            Log("HEADLINE_CHOICES: A=" + textA.Substring(0, Math.Min(textA.Length, 80))
                + " | B=" + textB.Substring(0, Math.Min(textB.Length, 80)));
            Speak(announcement);
        }

        // Looks up HeadlineChoice.m_ChoiceDescription by matching video clip names.
        private bool _broadcastChoicesDumped = false;

        private void GetChoiceDescriptionsByClipName(string clip3, string clip4,
                                                     out string descA, out string descB,
                                                     out float showAt)
        {
            descA = null; descB = null; showAt = 0f;

            MonoBehaviour cc = null;
            foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                if (mb != null && mb.GetType().Name == "ChoicesController") { cc = mb; break; }
            if (cc == null) { Log("BROADCAST_CHOICES: ChoicesController not found"); return; }

            var allSets = GetAllHeadlineSets(cc);
            if (allSets == null || allSets.Count == 0)
            { Log("BROADCAST_CHOICES: no HeadlineSets found"); return; }

            // Strategy 1: match HeadlineChoice.m_ChoiceSRTData.name against clip3/clip4.
            if (!string.IsNullOrEmpty(clip3) || !string.IsNullOrEmpty(clip4))
            {
                foreach (object hs in allSets)
                {
                    if (hs == null) continue;
                    var choices = hs.GetType().GetField("m_HeadlineChoices", _bf)?.GetValue(hs) as System.Collections.IList
                               ?? hs.GetType().GetField("m_Choices", _bf)?.GetValue(hs) as System.Collections.IList;
                    if (choices == null || choices.Count == 0) continue;
                    string foundA = null, foundB = null;
                    foreach (var ch in choices)
                    {
                        if (ch == null) continue;
                        var srtObj = ch.GetType().GetField("m_ChoiceSRTData", _bf)?.GetValue(ch) as UnityEngine.Object;
                        string srtName = srtObj?.name ?? "";
                        var desc = (ch.GetType().GetField("m_ChoiceDescription", _bf)?.GetValue(ch) as string)?.Trim();
                        if (!string.IsNullOrEmpty(clip3) && srtName.StartsWith(clip3, StringComparison.OrdinalIgnoreCase))
                            foundA = desc;
                        if (!string.IsNullOrEmpty(clip4) && srtName.StartsWith(clip4, StringComparison.OrdinalIgnoreCase))
                            foundB = desc;
                    }
                    if (!string.IsNullOrEmpty(foundA) || !string.IsNullOrEmpty(foundB))
                    {
                        descA = foundA; descB = foundB;
                        showAt = ReadShowChoicesAt(hs);
                        Log("BROADCAST_CHOICES: SRT match — A=" + (descA ?? "null") + " B=" + (descB ?? "null") + " showAt=" + showAt);
                        return;
                    }
                }
                Log("BROADCAST_CHOICES: SRT match found no choice for clip3=" + clip3);
            }

            // Strategy 2: find HeadlineSet by intro SRT prefix, then read choices by position.
            string cam1Clip = cameraClipSourceNames[1] ?? "";
            int sp = cam1Clip.IndexOf(' ');
            string prefix = sp > 0 ? cam1Clip.Substring(0, sp) : cam1Clip;
            if (!string.IsNullOrEmpty(prefix))
            {
                foreach (object hs in allSets)
                {
                    if (hs == null) continue;
                    var srtArr = hs.GetType().GetField("m_IntroSRTDatas", _bf)?.GetValue(hs) as System.Array;
                    if (srtArr == null) continue;
                    bool hit = false;
                    foreach (var srt in srtArr)
                    {
                        var o = srt as UnityEngine.Object;
                        if (o != null && o.name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) { hit = true; break; }
                    }
                    if (!hit) continue;
                    if (ReadChoicesFromHeadlineSet(hs, out descA, out descB))
                    {
                        showAt = ReadShowChoicesAt(hs);
                        Log("BROADCAST_CHOICES: intro SRT prefix '" + prefix + "' — A=" + (descA ?? "null") + " B=" + (descB ?? "null") + " showAt=" + showAt);
                        return;
                    }
                }
                Log("BROADCAST_CHOICES: intro SRT prefix '" + prefix + "' matched no set with choices");
            }

            if (!_broadcastChoicesDumped)
            {
                _broadcastChoicesDumped = true;
                Log("BROADCAST_CHOICES: all strategies failed. cam1=" + cam1Clip + " clip3=" + clip3 + " clip4=" + clip4);
            }
        }

        private float ReadShowChoicesAt(object hs)
        {
            var f = hs.GetType().GetField("m_ShowChoicesAtSeconds", _bf);
            if (f != null) try { return (float)f.GetValue(hs); } catch { }
            return 0f;
        }

        private System.Collections.IList GetAllHeadlineSets(MonoBehaviour cc)
        {
            var allHS = cc.GetType().GetField("m_AllHeadlineSets", _bf)?.GetValue(cc);
            if (allHS == null) return null;
            return allHS.GetType().GetField("m_HeadlineSets", _bf)?.GetValue(allHS) as System.Collections.IList;
        }

        private bool ReadChoicesFromHeadlineSet(object hs, out string descA, out string descB)
        {
            descA = null; descB = null;
            if (hs == null) return false;
            foreach (var listField in new[] { "m_HeadlineChoices", "m_Choices" })
            {
                var choices = hs.GetType().GetField(listField, _bf)?.GetValue(hs) as System.Collections.IList;
                if (choices == null || choices.Count < 2) continue;
                var c0 = choices[0]; var c1 = choices[1];
                descA = (c0?.GetType().GetField("m_ChoiceDescription", _bf)?.GetValue(c0) as string)?.Trim();
                descB = (c1?.GetType().GetField("m_ChoiceDescription", _bf)?.GetValue(c1) as string)?.Trim();
                if (!string.IsNullOrEmpty(descA) || !string.IsNullOrEmpty(descB)) return true;
            }
            return false;
        }

        // Walks HeadlineDefinitionListComponent → HeadlineDefinition → HeadlineSet →
        // HeadlineChoiceOptions → HeadlineChoice.m_ChoiceDescription to get A/B text
        // when the on-screen buttons have no TMP text attached.
        private void GetHeadlineChoiceDescriptions(out string textA, out string textB)
        {
            textA = null; textB = null;
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            MonoBehaviour hdlc = null;
            foreach (var mb in Resources.FindObjectsOfTypeAll<MonoBehaviour>())
            {
                if (mb != null && mb.GetType().Name == "HeadlineDefinitionListComponent")
                { hdlc = mb; break; }
            }
            if (hdlc == null) return;

            var defsField = hdlc.GetType().GetField("m_HeadlineDefinitions", bf);
            var defs = defsField?.GetValue(hdlc) as System.Collections.IList;
            if (defs == null) return;

            foreach (var def in defs)
            {
                if (def == null) continue;
                // Resolve the HeadlineSet for this definition (fixed or first option).
                object headlineSet = null;
                var fixedField = def.GetType().GetField("m_FixedSet", bf);
                headlineSet = fixedField?.GetValue(def);
                if (headlineSet == null)
                {
                    var optsField = def.GetType().GetField("m_HeadlineSetOptions", bf);
                    var opts = optsField?.GetValue(def) as System.Collections.IList;
                    if (opts != null && opts.Count > 0 && opts[0] != null)
                    {
                        var setRef = opts[0].GetType().GetField("m_HeadlineSet", bf);
                        headlineSet = setRef?.GetValue(opts[0]);
                    }
                }
                if (headlineSet == null) continue;

                // HeadlineSet.m_HeadlineChoiceOptions → list of HeadlineChoiceOptions groups
                var choiceOptsField = headlineSet.GetType().GetField("m_HeadlineChoiceOptions", bf);
                var choiceOptGroups = choiceOptsField?.GetValue(headlineSet) as System.Collections.IList;
                if (choiceOptGroups == null || choiceOptGroups.Count == 0) continue;

                // Take the first group's m_HeadlineChoiceOptions list (the A/B choices)
                var group = choiceOptGroups[0];
                if (group == null) continue;
                var innerField = group.GetType().GetField("m_HeadlineChoiceOptions", bf);
                var choices = innerField?.GetValue(group) as System.Collections.IList;
                if (choices == null || choices.Count < 2) continue;

                // choices[0] = A, choices[1] = B
                var ca = choices[0]; var cb = choices[1];
                if (ca == null || cb == null) continue;
                var descField = ca.GetType().GetField("m_ChoiceDescription", bf);
                string a = descField?.GetValue(ca) as string;
                string b = (cb.GetType().GetField("m_ChoiceDescription", bf))?.GetValue(cb) as string;
                if (!string.IsNullOrEmpty(a) || !string.IsNullOrEmpty(b))
                {
                    textA = a?.Trim();
                    textB = b?.Trim();
                    return; // Use the first definition that has choices
                }
            }
        }

        // Finds the first visible, interactable Button whose label is exactly 'letter'.
        private GameObject FindSingleLetterButton(string letter)
        {
            foreach (var sel in Selectable.allSelectablesArray)
            {
                if (sel == null) continue;
                var btn = sel.GetComponent<Button>();
                if (btn == null || !btn.IsInteractable()) continue;
                if (!sel.gameObject.activeInHierarchy) continue;
                if (!IsActuallyVisible(sel.gameObject)) continue;

                string lbl = GetLabel(sel.gameObject)?.Trim();
                if (lbl != null && lbl.Equals(letter, StringComparison.OrdinalIgnoreCase))
                    return sel.gameObject;
            }
            return null;
        }

        // Returns the meaningful nearby text that describes what the player will choose
        // by pressing this button. Skips the button's own label and any single-character text.
        private string GetChoiceContextText(GameObject buttonGo)
        {
            string ownLabel = GetLabel(buttonGo)?.Trim();

            // Walk up parent chain looking for sibling text that isn't the button's label
            Transform parent = buttonGo.transform.parent;
            for (int level = 0; level < 4 && parent != null; level++, parent = parent.parent)
            {
                foreach (var t in parent.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (t.transform.IsChildOf(buttonGo.transform)) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text)) continue;
                    if (text.Length <= 2) continue; // skip single letters like "A" or "B"
                    if (ownLabel != null && text.Equals(ownLabel, StringComparison.OrdinalIgnoreCase)) continue;
                    return text;
                }
                foreach (var t in parent.GetComponentsInChildren<Text>(false))
                {
                    if (t.transform.IsChildOf(buttonGo.transform)) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text)) continue;
                    if (text.Length <= 2) continue;
                    if (ownLabel != null && text.Equals(ownLabel, StringComparison.OrdinalIgnoreCase)) continue;
                    return text;
                }
            }
            return null;
        }

        // ── Tip scanner ───────────────────────────────────────────────────────

        // Polls for on-screen text throughout a scene (loading + gameplay).
        // The 0.5-second grace period lets fast menu→menu transitions complete
        // before the first scan, avoiding spurious announcements.
        // Runs indefinitely until a new scene transition restarts it.
        private IEnumerator ScanForTipsCoroutine()
        {
            yield return new WaitForSeconds(0.5f);
            while (true)
            {
                ScanForTips();
                yield return new WaitForSeconds(1.5f);
            }
        }

        // Scans all active canvases for non-interactive text (loading tips, day titles,
        // story panels, choice descriptions) and speaks new text as it appears.
        private void ScanForTips()
        {
            // Pause while any screen-space menu is showing — prevents reading background
            // game-world content while a menu is visible (including the brief window
            // after UNITY_SEL→null when virtualList is cleared but menu still shows).
            if (HasVisibleScreenSpaceMenu()) return;

            // Don't interrupt active menu navigation — let the user finish pressing keys.
            // After 2 seconds of no navigation, resume scanning.
            if (Time.time - lastNavigationTime < 2.0f) return;

            foreach (var canvas in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!canvas.gameObject.activeInHierarchy) continue;
                if (canvas != canvas.rootCanvas) continue;
                // Skip subtitle/narration canvases — game audio already reads these aloud
                // and NVDA picks up the audio; the mod re-reading them causes double speech.
                if (canvas.name.IndexOf("Subtitle", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                // "Menus Canvas" contains Dave tutorial narration ("That's the one you control.")
                // which is NOT character dialogue (no "Name: " prefix) but is mid-narration
                // script text already read by game voice-over — skip the whole canvas.
                if (canvas.name.Equals("Menus Canvas", StringComparison.OrdinalIgnoreCase)) continue;

                foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (IsNoiseText(text)) { spokenTips.Add(text); continue; }
                    // For short text (5–19 chars), only read if it looks like a scene title
                    if (text.Length < 20 && !LooksLikeSceneTitle(text)) continue;
                    // Skip character dialogue ("Receptionist: Hi David..." etc.)
                    if (IsDialogueText(text)) { spokenTips.Add(text); continue; }
                    // Skip mid-sentence fragments — narration text that starts mid-sentence
                    // (e.g. "towards all those screens.") is already read by game audio.
                    if (char.IsLower(text[0])) { spokenTips.Add(text); continue; }
                    // Skip if already spoken by either scanner
                    if (spokenTips.Contains(text) || spokenHeadlines.Contains(text)) { spokenTips.Add(text); continue; }
                    // Skip text that was just announced by the button description system
                    if (text == lastDescriptionSpoken) { spokenTips.Add(text); continue; }

                    Log("TIP [" + canvas.name + "]: " + text.Substring(0, Math.Min(text.Length, 100)));
                    spokenTips.Add(text);
                    spokenHeadlines.Add(text); // prevent headline scanner from re-reading it
                    Speak(text);
                    return; // One at a time; next scan catches additional texts
                }
                foreach (var t in canvas.GetComponentsInChildren<Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (IsNoiseText(text)) { spokenTips.Add(text); continue; }
                    if (text.Length < 20 && !LooksLikeSceneTitle(text)) continue;
                    if (IsDialogueText(text)) { spokenTips.Add(text); continue; }
                    if (char.IsLower(text[0])) { spokenTips.Add(text); continue; }
                    if (spokenTips.Contains(text) || spokenHeadlines.Contains(text)) { spokenTips.Add(text); continue; }
                    if (text == lastDescriptionSpoken) { spokenTips.Add(text); continue; }

                    Log("TIP [" + canvas.name + "]: " + text.Substring(0, Math.Min(text.Length, 100)));
                    spokenTips.Add(text);
                    spokenHeadlines.Add(text);
                    Speak(text);
                    return;
                }
            }
        }

        // Returns true if short text looks like a scene/day title that should be spoken.
        // Catches "Day 1", "Day One", "Week 2", "Episode 3", "Year 1", "Month 3", etc.
        private bool LooksLikeSceneTitle(string text)
        {
            string[] keywords = { "Day ", "Week ", "Month ", "Year ", "Episode ", "Chapter ", "Part ", "Scene " };
            foreach (var kw in keywords)
                if (text.StartsWith(kw, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        // Returns true if the text is character dialogue spoken by an NPC/narrator.
        // Pattern: "SingleWord: rest of sentence" — e.g. "Receptionist: Hi David..."
        // These are already read by NVDA via game subtitles; the mod should not re-read them.
        private bool IsDialogueText(string text)
        {
            int ci = text.IndexOf(": ");
            if (ci >= 3 && ci <= 20)
            {
                string prefix = text.Substring(0, ci);
                if (!prefix.Contains(" ") && !prefix.Contains("\t"))
                {
                    bool allLetters = true;
                    foreach (char c in prefix)
                        if (!char.IsLetter(c) && c != '\'' && c != '-') { allLetters = false; break; }
                    if (allLetters) return true;
                }
            }
            return false;
        }

        // Returns true if the game currently has a visible interactive menu open.
        // Used to pause scanners and suppress gameplay keys during menu navigation.
        private bool HasActiveMenuItems()
        {
            return virtualList.Length > 1;
        }

        // Returns true if any screen-space (non-WorldSpace) Selectable is currently
        // visible and interactable.  Unlike HasActiveMenuItems(), which relies on the
        // (potentially stale) virtualList, this does a live scan — so it returns true
        // during the brief window after UNITY_SEL→null when virtualList has just been
        // cleared but a screen-space menu is still showing on screen.
        private bool HasVisibleScreenSpaceMenu()
        {
            foreach (var s in Selectable.allSelectablesArray)
            {
                if (s == null || !s.gameObject.activeInHierarchy) continue;
                if (!IsActuallyVisible(s.gameObject)) continue;
                if (!s.IsInteractable()) continue;
                var c = s.GetComponentInParent<Canvas>();
                if (c != null && c.renderMode != RenderMode.WorldSpace) return true;
            }
            return false;
        }

        // Returns true if a GameObject (or any ancestor) is hidden by a CanvasGroup with alpha=0.
        // This filters out menu buttons that exist in the hierarchy but are visually hidden
        // during gameplay (e.g. the main menu faded out behind the broadcast room).
        private bool IsActuallyVisible(GameObject go)
        {
            Transform t = go.transform;
            while (t != null)
            {
                var cg = t.GetComponent<CanvasGroup>();
                if (cg != null && cg.alpha < 0.01f) return false;
                t = t.parent;
            }
            return true;
        }

        // Returns true if the text is UI noise that should never be spoken:
        // version strings, section header labels, internal identifiers.
        private bool IsNoiseText(string text)
        {
            // Version strings like "2024.10.04b.TL"
            if (text.Length > 4 && char.IsDigit(text[0]) && char.IsDigit(text[1])
                && char.IsDigit(text[2]) && char.IsDigit(text[3]) && text[4] == '.')
                return true;

            // Clock format placeholders like "HH:HH:HH", "HH:MM:SS" — LED display before it gets a real time
            bool allClockChars = true;
            foreach (char c in text) if (c != 'H' && c != 'M' && c != 'S' && c != ':' && c != ' ') { allClockChars = false; break; }
            if (allClockChars && text.Contains(":")) return true;

            // Known UI section headers and labels that aren't content
            string[] knownNoise = {
                "Broadcast Frequency", "Save Games", "Checkpoints",
                "Current Save Game", "Current Checkpoint", "Previous Checkpoints",
                "Additional Content", "Save Game", "Playthrough"
            };
            foreach (var n in knownNoise)
                if (text.Equals(n, StringComparison.OrdinalIgnoreCase)) return true;

            return false;
        }

        // Activates the last announced clickable world object (phone, prompt, etc.)
        // Called when Enter is pressed and no virtual cursor is active.
        // Strategy:
        //   1. Try the tracked UI-layer clickable (Button / EventTrigger in parent chain).
        //   2. Fall back to a 3D physics raycast from the centre of the screen, which
        //      covers the room objects the game expects you to click with the mouse.
        private void ClickLastWorldObject()
        {
            // Refuse to click when any screen-space menu is visible — prevents
            // SimulateMouseClick() from accidentally activating menu items during
            // the brief window after UNITY_SEL→null when virtualList is empty.
            if (HasVisibleScreenSpaceMenu()) { Log("CLICK_WORLD: blocked — screen-space menu visible"); return; }

            // If the camera is aimed at a PossessableSwitch, toggle it directly.
            // This handles all world switches (fuse box, circuit breakers, etc.)
            // without needing a WorldSpace prompt on screen.
            if (lastHoveredSwitch != null && lastHoveredSwitch.gameObject.activeInHierarchy)
            {
                ToggleHoveredSwitch();
                return;
            }

            // ── Try tracked UI clickable ──────────────────────────────────────
            if (lastClickableWorldObject != null && lastClickableWorldObject.activeInHierarchy)
            {
                var go = lastClickableWorldObject;
                Log("CLICK_WORLD: " + go.name);
                try
                {
                    var ptr = new PointerEventData(EventSystem.current);
                    ptr.position = Camera.main != null
                        ? (Vector2)Camera.main.WorldToScreenPoint(go.transform.position)
                        : (Vector2)go.transform.position;
                    ptr.button = PointerEventData.InputButton.Left;

                    var btn = go.GetComponent<Button>();
                    if (btn != null && btn.IsInteractable()) { btn.onClick.Invoke(); Speak(T("activated")); return; }

                    ExecuteEvents.Execute(go, ptr, ExecuteEvents.pointerClickHandler);
                    ExecuteEvents.Execute(go, ptr, ExecuteEvents.submitHandler);
                    if (go.transform.parent != null)
                        ExecuteEvents.Execute(go.transform.parent.gameObject, ptr, ExecuteEvents.pointerClickHandler);

                    Speak(T("activated"));
                    return;
                }
                catch (Exception ex) { Log("CLICK_WORLD_ERR: " + ex.Message); }
            }

            // ── Try clicking last hovered UI element ──────────────────────────────────────
            if (lastHoveredUIObject != null && lastHoveredUIObject.activeInHierarchy)
            {
                // Check if the element lives on a WorldSpace canvas.
                // WorldSpace canvas elements (e.g. "Answer Call" phone prompt) are overlaid
                // on 3D room objects in the game world. The GAME interacts with those objects
                // via Input.GetMouseButtonDown(0) + its own Physics.Raycast — NOT via Unity's
                // EventSystem. The only reliable way to trigger them is a real Windows mouse
                // click, which Unity's Input system WILL detect on the next frame.
                var uiCanvas = lastHoveredUIObject.GetComponentInParent<Canvas>();
                bool isWorldSpace = uiCanvas != null && uiCanvas.renderMode == RenderMode.WorldSpace;

                if (isWorldSpace)
                {
                    Log("CLICK_WORLDSPACE: " + lastHoveredUIObject.name
                        + " | path=" + GetShortPath(lastHoveredUIObject.transform));

                    // Strategy 1: real Windows mouse click — triggers Input.GetMouseButtonDown(0).
                    SimulateMouseClick();

                    // Strategy 2: send interaction messages up the WorldSpace canvas hierarchy.
                    // The prompt container (e.g. "P02a Answer") may have its own Answer/Interact handler.
                    Transform wt = lastHoveredUIObject.transform;
                    for (int wd = 0; wd < 6 && wt != null; wd++, wt = wt.parent)
                    {
                        wt.gameObject.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                        wt.gameObject.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                        wt.gameObject.SendMessage("Answer",      SendMessageOptions.DontRequireReceiver);
                        wt.gameObject.SendMessage("Use",         SendMessageOptions.DontRequireReceiver);
                    }

                    // Strategy 3: RaycastAll (ALL layers + trigger colliders) along the camera's
                    // look direction. Skip room geometry AND doors so the ray continues into the
                    // corridor past the door and interacts with everything it finds there.
                    if (Camera.main != null)
                    {
                        var camPos = Camera.main.transform.position;
                        var aimDir = Camera.main.transform.forward;
                        var camRay = new Ray(camPos, aimDir);
                        var allHits = Physics.RaycastAll(camRay, 200f, ~0,
                            QueryTriggerInteraction.Collide);
                        System.Array.Sort(allHits, (a, b) => a.distance.CompareTo(b.distance));

                        foreach (var h in allHits)
                        {
                            var hitGo = h.collider.gameObject;
                            Log("CLICK_WORLDSPACE_3D_ALL: " + hitGo.name
                                + " | layer=" + hitGo.layer
                                + " | dist=" + h.distance.ToString("F2")
                                + " | path=" + GetShortPath(hitGo.transform));

                            bool skip = false;
                            Transform ht = hitGo.transform;
                            for (int d = 0; d < 4 && ht != null; d++, ht = ht.parent)
                            {
                                if (ht.name.Contains("SimpleRoom") || ht.name.Contains("RoomCollider"))
                                { skip = true; break; }
                                // Don't stop at doors — continue into the corridor.
                                if (ht.name.Contains("Door") || ht.name.Contains("door"))
                                { skip = true; break; }
                            }
                            if (skip) { Log("CLICK_WORLDSPACE_3D_SKIP: " + hitGo.name); continue; }

                            Log("CLICK_WORLDSPACE_3D_HIT: " + hitGo.name);
                            hitGo.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                            hitGo.SendMessage("OnMouseUp",   SendMessageOptions.DontRequireReceiver);
                            hitGo.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                            hitGo.SendMessage("Answer",      SendMessageOptions.DontRequireReceiver);
                            hitGo.SendMessage("Use",         SendMessageOptions.DontRequireReceiver);
                            if (hitGo.transform.parent != null)
                            {
                                hitGo.transform.parent.gameObject.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                                hitGo.transform.parent.gameObject.SendMessage("Answer",      SendMessageOptions.DontRequireReceiver);
                            }
                            // No break — interact with every non-geometry object along the ray.
                        }
                    }

                    // Strategy 4: OverlapSphere 5 m ahead of the camera (through the door, into
                    // the corridor where the phone sits). QueryTriggerInteraction.Collide ensures
                    // trigger-only colliders (e.g. a phone trigger zone) are also returned.
                    var overlapCenter = Camera.main != null
                        ? Camera.main.transform.position + Camera.main.transform.forward * 5f
                        : Vector3.zero;
                    var overlapHits = Physics.OverlapSphere(overlapCenter, 3f, ~0,
                        QueryTriggerInteraction.Collide);
                    foreach (var col in overlapHits)
                    {
                        Log("OVERLAP_HIT: " + col.name
                            + " | layer=" + col.gameObject.layer
                            + " | path=" + GetShortPath(col.transform));
                        col.gameObject.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                        col.gameObject.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                        col.gameObject.SendMessage("Answer",      SendMessageOptions.DontRequireReceiver);
                        if (col.transform.parent != null)
                            col.transform.parent.gameObject.SendMessage("Answer", SendMessageOptions.DontRequireReceiver);
                    }

                    // Strategy 5: walk the WorldSpace canvas hierarchy and call any
                    // non-Unity MonoBehaviour methods that sound like interaction triggers.
                    // This finds the game's tutorial completion handler directly.
                    Transform wh = lastHoveredUIObject.transform;
                    for (int d = 0; d < 8 && wh != null; d++, wh = wh.parent)
                    {
                        foreach (var mb in wh.GetComponents<MonoBehaviour>())
                        {
                            if (mb == null) continue;
                            var mType = mb.GetType();
                            // Skip Unity built-in components.
                            var ns = mType.Namespace ?? "";
                            if (ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro")) continue;
                            Log("CANVAS_MB: " + mType.Name + " | go=" + wh.name);
                            foreach (var mn in new[] { "Complete", "Trigger", "OnInteract",
                                                        "Activate", "Answer", "OnAnswer",
                                                        "AnswerPhone", "Proceed", "OnComplete" })
                            {
                                var mi = mType.GetMethod(mn,
                                    System.Reflection.BindingFlags.Public |
                                    System.Reflection.BindingFlags.NonPublic |
                                    System.Reflection.BindingFlags.Instance);
                                if (mi != null && mi.GetParameters().Length == 0)
                                {
                                    Log("CANVAS_MB_CALL: " + mType.Name + "." + mn);
                                    try { mi.Invoke(mb, null); } catch (Exception ex) { Log("CANVAS_MB_ERR: " + ex.Message); }
                                }
                            }
                        }
                    }

                    // Strategy 6: context-aware targeted interaction.
                    // Reads the tutorial prompt name from the WorldSpace canvas path, then
                    // directly activates the correct scene object — no broad scanning.
                    try
                    {
                        // Extract the "Prompt XX - ..." node name from the canvas hierarchy.
                        string promptNode = "";
                        Transform pT = lastHoveredUIObject.transform;
                        for (int d = 0; d < 6 && pT != null; d++, pT = pT.parent)
                            if (pT.name.StartsWith("Prompt ")) { promptNode = pT.name; break; }
                        Log("PROMPT: " + (promptNode.Length > 0 ? promptNode : "(unknown)"));

                        var lp = promptNode.ToLower();

                        if (lp.Contains("answer"))
                        {
                            // Telephone.ForceClickAnswerButton() is on the Intercom root object
                            // (confirmed via Assembly-CSharp.dll reflection).
                            var intercomGo = GameObject.Find("Intercom");
                            if (intercomGo != null)
                            {
                                var dir = GetRelativeDirection(intercomGo.transform.position);
                                Speak("Phone is " + dir + ".");
                            }
                            // Telephone component is on the Intercom root — no need for children.
                            ActivateSceneObject("Intercom", false);
                        }
                        else if (lp.Contains("switch") || lp.Contains("trip"))
                        {
                            var switchGo = GameObject.Find("Trip Switch");
                            if (switchGo != null)
                            {
                                // SwitchOn sets state (idempotent — safe to call multiple times).
                                CallSingleMethod(switchGo, "SwitchOn");
                                // OnMouseDown on the Switch child plays the click animation/sound.
                                // Called via SendMessage so it only fires on that specific child.
                                var switchChild = switchGo.transform.Find("Switch");
                                if (switchChild != null)
                                    switchChild.gameObject.SendMessage("OnMouseDown",
                                        SendMessageOptions.DontRequireReceiver);
                            }
                        }
                        else if (lp.Contains("look") || lp.Contains("turn") || lp.Contains("face"))
                        {
                            // Movement/look prompts — guide the player.
                            // Try to give a specific direction from the prompt name itself.
                            string dir2 = lp.Contains("left")  ? "left"
                                        : lp.Contains("right") ? "right"
                                        : lp.Contains("up")    ? "up"
                                        : lp.Contains("down")  ? "down"
                                        : "";
                            Speak(dir2.Length > 0
                                ? "Turn " + dir2 + " using JKLI keys."
                                : "Use JKLI keys to look around.");
                        }
                        else
                        {
                            // Unknown prompt: fall back to camera-forward 3D raycast only
                            // (Strategies 1-3 already ran above; nothing more to do here).
                            Log("PROMPT_UNKNOWN: no targeted handler, relying on raycast");
                        }
                    }
                    catch (Exception ex6) { Log("STR6_ERR: " + ex6.Message); }

                    Speak(T("activated"));
                    return;
                }

                // Screen-space canvas: walk up parent chain with pointer + message events
                Log("CLICK_UI: " + lastHoveredUIObject.name + " | path=" + GetShortPath(lastHoveredUIObject.transform));
                try
                {
                    var ptr = new PointerEventData(EventSystem.current);
                    ptr.button = PointerEventData.InputButton.Left;
                    ptr.position = Camera.main != null
                        ? (Vector2)Camera.main.WorldToScreenPoint(lastHoveredUIObject.transform.position)
                        : (Vector2)Input.mousePosition;

                    Transform t = lastHoveredUIObject.transform;
                    for (int d = 0; d < 6 && t != null; d++, t = t.parent)
                    {
                        var node = t.gameObject;
                        ExecuteEvents.Execute(node, ptr, ExecuteEvents.pointerDownHandler);
                        ExecuteEvents.Execute(node, ptr, ExecuteEvents.pointerClickHandler);
                        ExecuteEvents.Execute(node, ptr, ExecuteEvents.pointerUpHandler);
                        node.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                        node.SendMessage("OnMouseUp",   SendMessageOptions.DontRequireReceiver);
                        node.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                        node.SendMessage("Answer",      SendMessageOptions.DontRequireReceiver);
                        node.SendMessage("Use",         SendMessageOptions.DontRequireReceiver);
                        node.SendMessage("Click",       SendMessageOptions.DontRequireReceiver);
                    }
                    Speak(T("activated"));
                    return;
                }
                catch (Exception ex) { Log("CLICK_UI_ERR: " + ex.Message); }
            }

            // ── Fallback: centre-screen 3D raycast (room objects, phone, etc.) ──
            // Use RaycastAll so we can skip pure collision-only containers (SimpleRoomColliders)
            // and find the first object that actually has interaction handlers.
            if (Camera.main != null)
            {
                var ray = Camera.main.ScreenPointToRay(
                    new Vector3(Screen.width * 0.5f, Screen.height * 0.5f, 0f));
                var hits = Physics.RaycastAll(ray, 200f);
                System.Array.Sort(hits, (a, b) => a.distance.CompareTo(b.distance));

                foreach (var hit in hits)
                {
                    var go = hit.collider.gameObject;
                    // Skip pure collision-box containers (SimpleRoomColliders etc.)
                    bool inColliderContainer = false;
                    Transform anc = go.transform.parent;
                    for (int d = 0; d < 3 && anc != null; d++, anc = anc.parent)
                        if (anc.name.IndexOf("Collider",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                            anc.name.IndexOf("Collision", StringComparison.OrdinalIgnoreCase) >= 0)
                        { inColliderContainer = true; break; }
                    if (inColliderContainer) continue;

                    Log("CLICK_3D: " + go.name + " | path=" + GetShortPath(go.transform));
                    go.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                    go.SendMessage("OnMouseUp",   SendMessageOptions.DontRequireReceiver);
                    go.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                    go.SendMessage("Use",         SendMessageOptions.DontRequireReceiver);
                    go.SendMessage("Click",       SendMessageOptions.DontRequireReceiver);
                    if (go.transform.parent != null)
                    {
                        var parent = go.transform.parent.gameObject;
                        parent.SendMessage("OnMouseDown", SendMessageOptions.DontRequireReceiver);
                        parent.SendMessage("Interact",    SendMessageOptions.DontRequireReceiver);
                        parent.SendMessage("Use",         SendMessageOptions.DontRequireReceiver);
                    }
                    Speak(T("activated"));
                    return;
                }

                Log("CLICK_3D: raycast hit nothing");
            }

            Speak("Nothing to interact with.");
        }

        // Returns true if the string is purely numeric / time / percentage (e.g. HUD values).
        private bool IsNumericText(string s)
        {
            foreach (char c in s)
                if (!char.IsDigit(c) && c != '.' && c != '%' && c != ':' && c != ' '
                    && c != '-' && c != '/' && c != ',')
                    return false;
            return s.Length > 0;
        }

        // If any selectable in the list lives inside a modal/dialog/prompt container,
        // returns only those items so the underlying screen items are hidden.
        private Selectable[] FilterToModal(Selectable[] items)
        {
            string[] modalKeywords = { "Prompt", "Dialog", "Modal", "Popup", "Confirm", "Alert" };
            var modalItems = new System.Collections.Generic.List<Selectable>();
            foreach (var s in items)
            {
                if (s == null) continue;
                Transform t = s.transform.parent;
                while (t != null)
                {
                    bool hit = false;
                    foreach (var kw in modalKeywords)
                        if (t.name.Contains(kw)) { hit = true; break; }
                    if (hit) { modalItems.Add(s); break; }
                    t = t.parent;
                }
            }
            return modalItems.Count > 0 ? modalItems.ToArray() : items;
        }

        // ── Room / game-world object hover detection ─────────────────────────

        // Checks what the mouse pointer is hovering over when in the game world
        // (not in a menu). Speaks the name of newly hovered objects — phone, TV,
        // mail, doors, tape rack, etc.
        private void CheckPointerOverGameObject()
        {
            // ── UI layer ──
            var pointerData = new PointerEventData(EventSystem.current);
            pointerData.position = Input.mousePosition;
            var uiRaycastResults = new System.Collections.Generic.List<RaycastResult>();
            EventSystem.current.RaycastAll(pointerData, uiRaycastResults);

            foreach (var r in uiRaycastResults)
            {
                var go = r.gameObject;
                if (go == null || !go.activeInHierarchy) continue;
                // Skip standard selectables — those are handled by virtual cursor
                if (go.GetComponent<Selectable>() != null) continue;
                // Skip objects that ARE menu containers (they contain many Selectables).
                if (go.GetComponentsInChildren<Selectable>(true).Length > 2) continue;

                // Skip subtitle canvas elements — game audio reads these aloud; the cursor
                // happens to sit over the subtitle overlay and would otherwise re-read each
                // line as it changes.  Canvas name: "Canvas - Subtitles WorldSpace".
                bool inSubtitleCanvas = false;
                for (Transform p = go.transform; p != null; p = p.parent)
                    if (p.name.IndexOf("Subtitle", StringComparison.OrdinalIgnoreCase) >= 0)
                    { inSubtitleCanvas = true; break; }
                if (inSubtitleCanvas) continue;

                string name = GetReadableObjectName(go);
                if (string.IsNullOrEmpty(name)) continue;

                // Always store the UI object so Enter can try clicking it
                lastHoveredUIObject = go;

                if (name != lastHoveredObjectName)
                {
                    lastHoveredObjectName = name;
                    Log("HOVER_UI: " + name + " | go=" + go.name + " | path=" + GetShortPath(go.transform));
                    // Track if this is a clickable world object (for Enter key activation)
                    TrackClickableContext(go, name);
                    // Don't re-speak text that was already announced by the headline/tip
                    // scanners — the hover moves frequently and would otherwise repeat
                    // persistent prompts like "Answer Call" on every mouse wiggle.
                    if (!spokenHeadlines.Contains(name) && !spokenTips.Contains(name))
                        Speak(name);
                }
                return; // topmost hit found
            }

        }

        // Runs the 3D camera-forward hover and the WorldSpace tutorial prompt tracker.
        // Called every frame from Update() WITHOUT the HasVisibleScreenSpaceMenu gate
        // so it fires even while the HUD is visible (which has Selectables that would
        // otherwise block CheckPointerOverGameObject from running at all).
        // Returns the PossessableSwitch MonoBehaviour on go or any ancestor, or null.
        private MonoBehaviour FindPossessableSwitch(GameObject go)
        {
            for (var t = go.transform; t != null; t = t.parent)
            {
                foreach (var mb in t.GetComponents<MonoBehaviour>())
                    if (mb != null && mb.GetType().Name == "PossessableSwitch") return mb;
            }
            return null;
        }

        private static readonly System.Reflection.BindingFlags _bf =
            System.Reflection.BindingFlags.Public |
            System.Reflection.BindingFlags.NonPublic |
            System.Reflection.BindingFlags.Instance;

        // Gets the human-readable label of a PossessableSwitch.
        private string GetSwitchLabel(MonoBehaviour ps)
        {
            // Try m_LabelText (TMP label on the switch object itself)
            var lt = ps.GetType().GetField("m_LabelText", _bf);
            if (lt != null)
            {
                object val = lt.GetValue(ps);
                if (val is TMPro.TMP_Text tmp && !string.IsNullOrEmpty(tmp.text))
                    return tmp.text.Trim();
                if (val is string s && !string.IsNullOrEmpty(s))
                    return s.Trim();
            }
            // Try m_DisplayName
            var dn = ps.GetType().GetField("m_DisplayName", _bf);
            string dnVal = dn?.GetValue(ps) as string;
            if (!string.IsNullOrEmpty(dnVal)) return dnVal.Trim();

            // Try any TMP_Text child
            string childText = FindTextIn(ps.gameObject, null);
            if (!string.IsNullOrEmpty(childText)) return childText.Trim();

            // Fallback: parent name cleaned up
            return ps.gameObject.name.Replace("(Clone)", "").Replace("_", " ").Trim();
        }

        // Gets the on/off state of any interactive switch type.
        // Tries every known field/property name across PossessableSwitch, MasterTripSwitch, Switch.
        private bool GetSwitchIsOn(MonoBehaviour ps)
        {
            var t = ps.GetType();
            foreach (var name in new[]{ "IsOn", "isOn", "IsSwitchedOn", "IsEnabled", "IsActive" })
            {
                var prop = t.GetProperty(name, _bf);
                if (prop != null) try { return (bool)prop.GetValue(ps, null); } catch { }
            }
            foreach (var name in new[]{ "m_IsOn", "_isOn", "isOn", "m_IsEnabled", "_isEnabled",
                                        "m_SwitchOn", "_switchOn", "m_TripSwitchOn",
                                        "m_IsActive", "_isActive",
                                        "<HasPower>k__BackingField" })
            {
                var field = t.GetField(name, _bf);
                if (field != null && field.FieldType == typeof(bool))
                    try { return (bool)field.GetValue(ps); } catch { }
            }
            return false;
        }

        // Toggles the currently hovered PossessableSwitch and announces the new state.
        private void ToggleHoveredSwitch()
        {
            if (lastHoveredSwitch == null || !lastHoveredSwitch.gameObject.activeInHierarchy)
            {
                // No switch directly hovered — also check the prompt path for trip/switch prompts
                return;
            }
            bool isOn = GetSwitchIsOn(lastHoveredSwitch);
            string toggleMethod = isOn ? "SwitchOff" : "SwitchOn";
            var m = lastHoveredSwitch.GetType().GetMethod(toggleMethod, _bf);
            if (m != null && m.GetParameters().Length == 0)
            {
                Log("SWITCH_TOGGLE: " + lastHoveredSwitch.gameObject.name + " → " + toggleMethod);
                try { m.Invoke(lastHoveredSwitch, null); }
                catch (Exception ex) { Log("SWITCH_TOGGLE_ERR: " + ex.Message); return; }
                // Also try OnMouseDown on the object itself for animation/sound
                lastHoveredSwitch.gameObject.SendMessage("OnMouseDown",
                    SendMessageOptions.DontRequireReceiver);
            }
            else
            {
                // Fallback: SendMessage
                lastHoveredSwitch.gameObject.SendMessage(toggleMethod,
                    SendMessageOptions.DontRequireReceiver);
            }
            bool newState = GetSwitchIsOn(lastHoveredSwitch);
            string label = GetSwitchLabel(lastHoveredSwitch);
            string stateWord = newState ? "on" : "off";
            // Update the hover cache so next announcement reflects new state
            lastHoveredWorldName = label + ", " + stateWord + ".";
            Log("SWITCH_RESULT: " + label + " is now " + stateWord);
            Speak(label + ", " + stateWord + ".");
        }

        private void DoWorldHover()
        {
            // The main menu uses a decorative living-room set. Announcing its objects
            // (Fireplace, Room, etc.) is noise — suppress hover until we're in gameplay.
            if (GameObject.Find("Updated Main Menu Living Room") != null) return;

            // ── 3D world layer ──
            // Camera.main requires the "MainCamera" tag; this game may not use it,
            // so fall back to the first enabled non-UI camera in the scene.
            Camera cam = Camera.main;
            if (cam == null)
            {
                foreach (var c in Camera.allCameras)
                {
                    if (!c.enabled) continue;
                    if (c.name.IndexOf("UI", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    if (c.name.IndexOf("Canvas", System.StringComparison.OrdinalIgnoreCase) >= 0) continue;
                    cam = c; break;
                }
            }
            if (cam != null)
            {
                var ray = new Ray(cam.transform.position, cam.transform.forward);
                var allHits = Physics.RaycastAll(ray, 20f);
                System.Array.Sort(allHits, (a, b) => a.distance.CompareTo(b.distance));
                bool foundHit = false;
                foreach (var h in allHits)
                {
                    if (h.distance < 0.5f) continue; // skip camera-attached colliders
                    var go = h.collider.gameObject;

                    // Check for PossessableSwitch on this object or any ancestor.
                    MonoBehaviour ps = FindPossessableSwitch(go);
                    if (ps != null)
                    {
                        string switchLabel = GetSwitchLabel(ps);
                        bool isOn = GetSwitchIsOn(ps);
                        string stateWord = isOn ? "on" : "off";
                        string fullName = switchLabel + ", " + stateWord + ".";
                        lastHoveredSwitch = ps;
                        if (fullName != lastHoveredWorldName)
                        {
                            lastHoveredWorldName = fullName;
                            Log("HOVER_SWITCH: " + fullName + " | go=" + go.name
                                + " | dist=" + h.distance.ToString("F1"));
                            Speak(fullName);
                        }
                        foundHit = true;
                        break;
                    }

                    string name = GetReadableObjectName(go);
                    if (string.IsNullOrEmpty(name)) continue; // geometry / room collider → skip
                    lastHoveredSwitch = null;
                    if (name != lastHoveredWorldName)
                    {
                        lastHoveredWorldName = name;
                        Log("HOVER_3D: " + name + " | dist=" + h.distance.ToString("F1")
                            + " | go=" + go.name + " | path=" + GetShortPath(go.transform));
                        Speak(name);
                    }
                    foundHit = true;
                    break;
                }
                if (!foundHit && lastHoveredWorldName != null)
                {
                    lastHoveredWorldName = null;
                    lastHoveredSwitch = null;
                }
            }

            // ── WorldSpace tutorial prompt tracker ──
            // Keeps lastHoveredUIObject pointed at whichever tutorial prompt is currently
            // visible so the Enter key can answer the phone, throw the switch, etc.
            var tutCanvas = GameObject.Find("Canvas - Master WorldSpace");
            if (tutCanvas != null)
            {
                foreach (var t in tutCanvas.GetComponentsInChildren<Transform>(true))
                {
                    if (!t.name.StartsWith("Prompt ")) continue;
                    if (!t.gameObject.activeInHierarchy) continue;
                    var tmp = t.GetComponentInChildren<TMPro.TMP_Text>(false);
                    if (tmp != null && tmp.gameObject.activeInHierarchy && !string.IsNullOrEmpty(tmp.text))
                    { lastHoveredUIObject = tmp.gameObject; break; }
                    var leg = t.GetComponentInChildren<UnityEngine.UI.Text>(false);
                    if (leg != null && leg.gameObject.activeInHierarchy && !string.IsNullOrEmpty(leg.text))
                    { lastHoveredUIObject = leg.gameObject; break; }
                }
            }
        }

        // Returns a human-readable name for a game-world object.
        // Priority: text child > known NFB name (parent walk) > own name > script ancestor.
        private string GetReadableObjectName(GameObject go)
        {
            // ── 1. Text child is the most accurate label ──
            string text = FindTextIn(go, null);
            if (!string.IsNullOrEmpty(text) && text.Length < 60) return text;

            // ── 2. Walk the full parent chain for known NFB scene object names ──
            // This lets us give a friendly name even when the raycast hits a child mesh/collider
            // (e.g. hovering the "Front" face of the FaxMachine returns "Fax Machine").
            for (var cur = go.transform; cur != null; cur = cur.parent)
            {
                switch (cur.name)
                {
                    case "hotlinebutton":    return "Walkman Button";
                    case "walkman":          return "Walkman (music player)";
                    case "handset":          return "Phone handset";
                    case "Handset_Wire":     return "Phone handset";
                    case "Intercom":         return "Phone (Intercom)";
                    case "Phone":            return "Phone";
                    case "Telephone":        return "Telephone";
                    case "Trip Switch":      return "Power Switch";
                    case "FaxMachine":       return "Fax Machine";
                    case "InTray":           return "In Tray";
                    case "Intercom 2":       return "Tannoy Speaker";
                    case "Intercom Speaker": return "Intercom Speaker";
                    case "NewtonCradle":     return "Newton's Cradle";
                    case "Jeremy Bobble":    return "Jeremy Bobble Head";
                }
                if (string.Equals(cur.name, "drinking bird Variant", StringComparison.OrdinalIgnoreCase))
                    return "Drinking Bird";
                if (string.Equals(cur.name, "AlanJamesSqueezeBall", StringComparison.OrdinalIgnoreCase))
                    return "Squeeze Ball";
            }

            // ── Pre-3: Skip objects with no game scripts in the full hierarchy ──
            // Prevents decorative/physics-only objects (hedges, post-process volumes,
            // room colliders, etc.) from being announced. Objects must have at least
            // one non-UnityEngine/TMPro MonoBehaviour somewhere in their parent chain.
            {
                bool hasGameScript = false;
                for (var sc = go.transform; sc != null && !hasGameScript; sc = sc.parent)
                    foreach (var mb in sc.GetComponents<MonoBehaviour>())
                    {
                        if (mb == null) continue;
                        var ns = mb.GetType().Namespace ?? "";
                        if (!ns.StartsWith("UnityEngine") && !ns.StartsWith("TMPro"))
                        { hasGameScript = true; break; }
                    }
                if (!hasGameScript) return null;
            }

            // ── 3. Use the object's own name, cleaned up ──
            string name = go.name.Replace("(Clone)", "").Trim();
            if (name.Length < 2) return null;
            if (name.StartsWith("_")) return null;

            // ── 4. Skip objects whose parent hierarchy contains a known collision container ──
            // Catches Unity primitives like "Cube (7)" inside SimpleRoomColliders, etc.
            Transform anc = go.transform.parent;
            for (int d = 0; d < 4 && anc != null; d++, anc = anc.parent)
            {
                string ancN = anc.name;
                if (ancN.IndexOf("Collider",  StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ancN.IndexOf("Collision", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    ancN.IndexOf("Trigger",   StringComparison.OrdinalIgnoreCase) >= 0)
                    return null;
            }

            // ── 5. Check skip lists — if generic, try ancestor fallback ──
            string[] skipExact = { "Image", "Text", "Panel", "Canvas", "Background",
                                   "Foreground", "Overlay", "Mask", "Root", "Container",
                                   "Holder", "Wrapper", "Group", "Screen", "Viewport",
                                   "Content", "Scroller", "Transition", "Audio",
                                   "Front", "Back", "Left", "Right", "Top", "Bottom",
                                   "Sides", "Side", "Centre", "Center", "Middle" };
                                   // Note: "Fader" intentionally removed — broadcast desk fader
                                   // objects ARE meaningful interactive controls.
            string[] skipContains = { "Blocker", "Collider", "Trigger", "Hitbox",
                                      "VU", "Halo", "Flash", "VFX", "FX", "Effect",
                                      "Fade", "Loading", "Cube(", "Display",
                                      "Post-process", "PostProcess" };

            bool nameIsGeneric = false;
            foreach (var skip in skipExact)
                if (name.Equals(skip, StringComparison.OrdinalIgnoreCase)) { nameIsGeneric = true; break; }
            if (!nameIsGeneric)
                foreach (var skip in skipContains)
                    if (name.IndexOf(skip, StringComparison.OrdinalIgnoreCase) >= 0) { nameIsGeneric = true; break; }

            if (!nameIsGeneric)
            {
                // ── 6. Insert spaces before capital letters: "FaxMachine" → "Fax Machine" ──
                // Also replace underscores and collapse double spaces from mixed naming.
                string src = name.Replace('_', ' ');
                var sb = new System.Text.StringBuilder();
                for (int i = 0; i < src.Length; i++)
                {
                    if (i > 0 && char.IsUpper(src[i]) && !char.IsUpper(src[i - 1]) && src[i - 1] != ' ')
                        sb.Append(' ');
                    sb.Append(src[i]);
                }
                string result6 = sb.ToString().Trim();
                while (result6.Contains("  ")) result6 = result6.Replace("  ", " ");
                return result6;
            }

            // ── 7. Name is generic — walk up to find the nearest game-script ancestor ──
            // Gives useful names when hovering a "Front"/"Sides" child of an interactive prop.
            for (var cur = go.transform.parent; cur != null; cur = cur.parent)
            {
                string curName = cur.name.Replace("(Clone)", "").Trim();
                if (curName.Length < 2) continue;
                foreach (var mb in cur.GetComponents<MonoBehaviour>())
                {
                    if (mb == null) continue;
                    var ns = mb.GetType().Namespace ?? "";
                    if (ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro")) continue;
                    // Found a game script — return this ancestor's cleaned name.
                    string src2 = curName.Replace('_', ' ');
                    var sb2 = new System.Text.StringBuilder();
                    for (int i = 0; i < src2.Length; i++)
                    {
                        if (i > 0 && char.IsUpper(src2[i]) && !char.IsUpper(src2[i - 1]) && src2[i - 1] != ' ')
                            sb2.Append(' ');
                        sb2.Append(src2[i]);
                    }
                    string result = sb2.ToString().Trim();
                    while (result.Contains("  ")) result = result.Replace("  ", " ");
                    if (!string.IsNullOrEmpty(result)) return result;
                }
            }

            return null;
        }

        // ── Tape keyboard system ─────────────────────────────────────────────
        //
        // Shift+1 through Shift+5  — select and announce a tape from the rack
        // Shift+0                  — announce total number of tapes available
        // Alt+1 through Alt+3      — load the selected tape into player slot 1/2/3

        private void HandleTapeKeys()
        {
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool alt   = Input.GetKey(KeyCode.LeftAlt)   || Input.GetKey(KeyCode.RightAlt);

            if (shift && !alt)
            {
                // Shift+0: count available tapes
                if (Input.GetKeyDown(KeyCode.Alpha0))
                {
                    RefreshTapeInventory();
                    Speak(tapeInventory.Count > 0
                        ? tapeInventory.Count + " tapes available. Press Shift and 1 through " + tapeInventory.Count + " to browse them."
                        : "No tapes found. Make sure you are at the broadcast desk.");
                    return;
                }

                for (int i = 0; i < 5; i++)
                {
                    if (Input.GetKeyDown((KeyCode)((int)KeyCode.Alpha1 + i)))
                    {
                        RefreshTapeInventory();
                        AnnounceTape(i);
                        return;
                    }
                }
            }

            if (alt && !shift)
            {
                for (int i = 0; i < 3; i++)
                {
                    if (Input.GetKeyDown((KeyCode)((int)KeyCode.Alpha1 + i)))
                    {
                        LoadSelectedTapeIntoSlot(i);
                        return;
                    }
                }
            }
        }

        private void RefreshTapeInventory()
        {
            tapeInventory.Clear();

            // The broadcast tape rack stores all playable tapes under a single "VHS Tapes"
            // container (confirmed in log: "VHS Tape (1) > VHS Tapes > Down View").
            // Targeting this container directly avoids the 48-item mess of rack hardware,
            // ad buttons, eject buttons, and wack-a-mole objects that keyword scanning picked up.
            var container = GameObject.Find("VHS Tapes");
            if (container != null)
            {
                foreach (Transform child in container.transform)
                {
                    if (!child.gameObject.activeInHierarchy) continue;
                    // Only direct children whose names start with "VHS Tape" — not the
                    // VHS_Tape mesh grandchildren inside each tape parent.
                    if (child.name.StartsWith("VHS Tape", StringComparison.OrdinalIgnoreCase))
                        tapeInventory.Add(child.gameObject);
                }
            }
            else
            {
                Log("TAPE_REFRESH: 'VHS Tapes' container not found in scene");
            }

            // Sort left-to-right, top-to-bottom (rack order)
            tapeInventory.Sort((a, b) =>
            {
                int yc = b.transform.position.y.CompareTo(a.transform.position.y);
                return yc != 0 ? yc : a.transform.position.x.CompareTo(b.transform.position.x);
            });

            Log("TAPE_REFRESH: found " + tapeInventory.Count);
            foreach (var t in tapeInventory)
                Log("  TAPE: " + t.name + " | path=" + GetShortPath(t.transform));
        }

        private void AnnounceTape(int index)
        {
            if (tapeInventory.Count == 0)
            {
                Speak(T("tape_not_found"));
                return;
            }
            if (index >= tapeInventory.Count)
            {
                Speak(T("tape_not_available", index + 1));
                return;
            }

            tapeSelectedIndex = index;
            var tape = tapeInventory[index];

            string label = GetTapeContentName(tape);
            if (string.IsNullOrEmpty(label)) label = FindTextIn(tape, null);
            if (string.IsNullOrEmpty(label)) label = "Tape " + (index + 1);

            Speak(label + ". " + T("tape_select_hint"));
        }

        private void LoadSelectedTapeIntoSlot(int slotIndex) // 0-based
        {
            if (tapeSelectedIndex < 0 || tapeSelectedIndex >= tapeInventory.Count)
            {
                Speak(T("tape_none_selected"));
                return;
            }

            var tape = tapeInventory[tapeSelectedIndex];

            // Find VHSPlayer on the target machine.
            // Log confirmed: VHSPlayer on VHS Machine (N) has InstantLoadTape(VHSTape).
            string machineName = "VHS Machine (" + (slotIndex + 1) + ")";
            var machine = GameObject.Find(machineName);
            if (machine == null)
            {
                Speak(T("tape_slot_not_found", slotIndex + 1));
                Log("LOAD_TAPE_MISSING_MACHINE: " + machineName);
                return;
            }

            MonoBehaviour vhsPlayer = null;
            foreach (var mb in machine.GetComponents<MonoBehaviour>())
                if (mb.GetType().Name == "VHSPlayer") { vhsPlayer = mb; break; }

            if (vhsPlayer == null)
            {
                Speak(T("tape_slot_not_ready", slotIndex + 1));
                Log("LOAD_TAPE_NO_VHSPLAYER: " + machineName);
                return;
            }

            // Find VHSTape component on the tape object.
            MonoBehaviour vhsTape = null;
            foreach (var mb in tape.GetComponents<MonoBehaviour>())
                if (mb.GetType().Name == "VHSTape") { vhsTape = mb; break; }

            if (vhsTape == null)
            {
                Speak(T("tape_read_error"));
                Log("LOAD_TAPE_NO_VHSTAPE: " + tape.name);
                return;
            }

            var method = vhsPlayer.GetType().GetMethod("InstantLoadTape");
            if (method == null)
            {
                Speak(T("tape_read_error"));
                Log("LOAD_TAPE_NO_METHOD on " + vhsPlayer.GetType().Name);
                return;
            }

            string tapeLabel = GetTapeContentName(tape);
            if (string.IsNullOrEmpty(tapeLabel)) tapeLabel = FindTextIn(tape, null);
            if (string.IsNullOrEmpty(tapeLabel)) tapeLabel = "Tape " + (tapeSelectedIndex + 1);

            try
            {
                method.Invoke(vhsPlayer, new object[] { vhsTape });
                Log("LOAD_TAPE_OK: " + tape.name + " -> " + machineName);
                Speak(T("tape_loaded", tapeLabel, slotIndex + 1));
                tapeSelectedIndex = -1;
            }
            catch (System.Exception ex)
            {
                Speak(T("tape_load_fail"));
                Log("LOAD_TAPE_EXCEPTION: " + ex.Message);
            }
        }

        // Reads VHSTape.myTitle directly via reflection.
        // VHSTape.myTitle confirmed to hold the human-readable show name.
        private string GetTapeContentName(GameObject tape)
        {
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            foreach (var mb in tape.GetComponentsInChildren<MonoBehaviour>(true))
            {
                if (mb == null) continue;
                var type = mb.GetType();
                if (type.Name != "VHSTape") continue;

                var field = type.GetField("myTitle", bf);
                if (field == null) continue;

                string val;
                try { val = field.GetValue(mb) as string; } catch { continue; }
                if (!string.IsNullOrEmpty(val)) return val.Trim();
            }

            return null;
        }

        // Finds the Nth tape player slot (0-based).
        // Log confirmed hierarchy: VHS Machine (N) > Slot 0N > Tape_Load_Point
        //                      and VHS Machine (N) > VHS_Machine > Slot > Tape_Load_Point
        // Tape_Load_Point is the actual drop target — not the Slot container itself.
        private GameObject FindTapeSlot(int slotIndex)
        {
            string machineName   = "VHS Machine (" + (slotIndex + 1) + ")";
            string outerSlotName = "Slot 0" + (slotIndex + 1);

            var machine = GameObject.Find(machineName);
            if (machine == null)
            {
                Log("SLOT_MACHINE_MISSING: " + machineName);
                return null;
            }

            // Primary: inner path VHS_Machine > Slot > Tape_Load_Point
            var vhsMachine = machine.transform.Find("VHS_Machine");
            if (vhsMachine != null)
            {
                var innerSlot = vhsMachine.Find("Slot");
                if (innerSlot != null)
                {
                    var lp = innerSlot.Find("Tape_Load_Point");
                    if (lp != null) { Log("SLOT_LP_INNER: " + GetShortPath(lp)); return lp.gameObject; }
                    Log("SLOT_INNER: " + GetShortPath(innerSlot)); return innerSlot.gameObject;
                }
            }

            // Secondary: outer path Slot 0N > Tape_Load_Point
            var outerSlot = machine.transform.Find(outerSlotName);
            if (outerSlot != null)
            {
                var lp = outerSlot.Find("Tape_Load_Point");
                if (lp != null) { Log("SLOT_LP_OUTER: " + GetShortPath(lp)); return lp.gameObject; }
                Log("SLOT_OUTER: " + GetShortPath(outerSlot)); return outerSlot.gameObject;
            }

            Log("SLOT_NO_SLOT: " + machineName + " found but no usable slot child");
            return null;
        }

        // Simulates a drag from 'source' to 'target' using Unity's EventSystem.
        // Works if the game uses standard IBeginDragHandler / IDropHandler interfaces.
        private void SimulateDragDrop(GameObject source, GameObject target)
        {
            try
            {
                // Camera.main requires "MainCamera" tag — this game doesn't use it.
                // Use the same fallback as DoWorldHover.
                Camera cam = Camera.main;
                if (cam == null)
                {
                    foreach (var c in Camera.allCameras)
                    {
                        if (!c.enabled) continue;
                        if (c.name.IndexOf("UI",     StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        if (c.name.IndexOf("Canvas", StringComparison.OrdinalIgnoreCase) >= 0) continue;
                        cam = c; break;
                    }
                }

                // Convert world positions to screen positions; fall back to screen centre.
                Vector2 srcPos = cam != null
                    ? (Vector2)cam.WorldToScreenPoint(source.transform.position)
                    : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);
                Vector2 tgtPos = cam != null
                    ? (Vector2)cam.WorldToScreenPoint(target.transform.position)
                    : new Vector2(Screen.width * 0.5f, Screen.height * 0.5f);

                var beginData = new PointerEventData(EventSystem.current)
                {
                    position      = srcPos,
                    pressPosition = srcPos,
                    button        = PointerEventData.InputButton.Left,
                    pointerDrag   = source
                };

                ExecuteEvents.Execute(source, beginData, ExecuteEvents.pointerDownHandler);
                ExecuteEvents.Execute(source, beginData, ExecuteEvents.beginDragHandler);

                var dropData = new PointerEventData(EventSystem.current)
                {
                    position    = tgtPos,
                    button      = PointerEventData.InputButton.Left,
                    pointerDrag = source
                };

                ExecuteEvents.Execute(source, dropData, ExecuteEvents.dragHandler);
                ExecuteEvents.Execute(target, dropData, ExecuteEvents.dropHandler);
                ExecuteEvents.Execute(source, dropData, ExecuteEvents.endDragHandler);
                ExecuteEvents.Execute(source, dropData, ExecuteEvents.pointerUpHandler);

                // Also try SendMessage in case the game uses monolithic OnDrop rather
                // than the IDropHandler interface.
                target.SendMessage("OnDrop", dropData, SendMessageOptions.DontRequireReceiver);

                Log("DRAG_DROP: " + source.name + " -> " + target.name
                    + " | cam=" + (cam != null ? cam.name : "null")
                    + " | srcPos=" + srcPos + " | tgtPos=" + tgtPos);
            }
            catch (Exception ex)
            {
                Log("DRAG_DROP_ERR: " + ex.Message);
                Logger.LogWarning("SimulateDragDrop failed: " + ex.Message);
            }
        }

        // ── Broadcast camera key announcements ───────────────────────────────

        // Broadcast-phase accessibility keys. Only active when no menu is open.
        //
        // Game keymap (handled by the game itself — mod does not interfere):
        //   1-4     — Vision mix (camera switch)
        //   F1-F4   — Sound mix left / up / right / down
        //   Space   — Censor
        //   Z/X/C   — Advert A / B / C
        //   Alt     — Interference adjust
        //   W/A/S/D — Look up / down / left / right
        //
        // Mod keys:
        //   F5  — Read all camera assignments aloud
        private void HandleBroadcastKeys()
        {
            bool shift = Input.GetKey(KeyCode.LeftShift) || Input.GetKey(KeyCode.RightShift);
            bool alt   = Input.GetKey(KeyCode.LeftAlt)   || Input.GetKey(KeyCode.RightAlt);
            bool ctrl  = Input.GetKey(KeyCode.LeftControl) || Input.GetKey(KeyCode.RightControl);
            if (shift || alt) return; // reserved for tape system

            // F5: read full camera lineup
            if (Input.GetKeyDown(KeyCode.F5))
                ReadAllCameraAssignments();

            // F6: read current broadcast clock time
            if (Input.GetKeyDown(KeyCode.F6))
                SpeakClockTime();

            // F: broadcast volume down
            if (!ctrl && Input.GetKeyDown(KeyCode.F))
                AdjustBroadcastVolume(-0.05f);

            // R: broadcast volume up
            if (!ctrl && Input.GetKeyDown(KeyCode.R))
                AdjustBroadcastVolume(+0.05f);

            // Ctrl+Up: interference up
            if (ctrl && Input.GetKeyDown(KeyCode.UpArrow))
                AdjustGroovedSlider("interferenceGroovedSlider", +0.05f);

            // Ctrl+Down: interference down
            if (ctrl && Input.GetKeyDown(KeyCode.DownArrow))
                AdjustGroovedSlider("interferenceGroovedSlider", -0.05f);

        }

        private MonoBehaviour cachedGodOfTheRoom = null;

        private MonoBehaviour GetGodOfTheRoom()
        {
            if (cachedGodOfTheRoom != null && cachedGodOfTheRoom.gameObject.activeInHierarchy)
                return cachedGodOfTheRoom;
            cachedGodOfTheRoom = null;
            foreach (var mb in FindObjectsOfType<MonoBehaviour>())
            {
                if (mb.GetType().Name == "GodOfTheRoom") { cachedGodOfTheRoom = mb; break; }
            }
            if (cachedGodOfTheRoom == null) Log("VOLUME: GodOfTheRoom not found");
            return cachedGodOfTheRoom;
        }

        private void AdjustBroadcastVolume(float delta)
        {
            var gotr = GetGodOfTheRoom();
            if (gotr == null) return;
            var bf = System.Reflection.BindingFlags.Instance
                   | System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic;
            var setMethod = gotr.GetType().GetMethod("SetBroadcastVolumeSlider", bf);
            if (setMethod == null) { Log("VOLUME: SetBroadcastVolumeSlider not found"); return; }

            // Read current value from the slider field
            var sliderField = gotr.GetType().GetField("broadcastVolumeGroovedSlider", bf);
            object slider = sliderField?.GetValue(gotr);
            float current = 0.5f;
            if (slider != null)
            {
                var valProp = slider.GetType().GetProperty("SliderValue",
                    System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public |
                    System.Reflection.BindingFlags.NonPublic);
                if (valProp != null) current = (float)valProp.GetValue(slider, null);
            }

            float newVal = Mathf.Clamp01(current + delta);
            setMethod.Invoke(gotr, new object[] { newVal });
            Log("VOLUME: " + Mathf.RoundToInt(current * 100) + "% -> " + Mathf.RoundToInt(newVal * 100) + "%");
        }

        private void AdjustGroovedSlider(string fieldName, float delta)
        {
            var gotr = GetGodOfTheRoom();
            if (gotr == null) return;
            var bf = System.Reflection.BindingFlags.Instance
                   | System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic;
            var sliderField = gotr.GetType().GetField(fieldName, bf);
            if (sliderField == null)
            {
                // Log all GroovedSlider-type fields once to help find the right name
                Log("SLIDER: field '" + fieldName + "' not found on GodOfTheRoom. Fields:");
                foreach (var f in gotr.GetType().GetFields(bf))
                    if (f.FieldType.Name.Contains("Slider") || f.FieldType.Name.Contains("Groov"))
                        Log("  field: " + f.Name + " (" + f.FieldType.Name + ")");
                return;
            }
            object slider = sliderField.GetValue(gotr);
            if (slider == null) { Log("SLIDER: " + fieldName + " is null"); return; }

            var sbf = System.Reflection.BindingFlags.Instance
                    | System.Reflection.BindingFlags.Public
                    | System.Reflection.BindingFlags.NonPublic;
            var valProp = slider.GetType().GetProperty("SliderValue", sbf);
            float current = valProp != null ? (float)valProp.GetValue(slider, null) : 0.5f;
            float newVal  = Mathf.Clamp01(current + delta);
            var setMethod = slider.GetType().GetMethod("SetSliderValue", sbf);
            if (setMethod != null) setMethod.Invoke(slider, new object[] { newVal, true });
            Log("SLIDER " + fieldName + ": " + Mathf.RoundToInt(current * 100)
                + "% -> " + Mathf.RoundToInt(newVal * 100) + "%");
        }

        // Runs continuously after each scene transition.
        // 1. Waits until at least one camera feed has content (broadcast desk is live).
        // 2. Announces the full camera lineup once ("Jeremy on camera 1. Meghan on camera 2...")
        // 3. Then watches for changes and announces each new assignment as it appears
        //    ("(Name) on camera 3") so the user always knows who is where.
        // Reads m_CurrentSubtitleText from the Television at 0-indexed position screenIdx
        // and extracts the speaker prefix ("Julia: hello" → "Julia").
        // Used ONLY at LIVE_CAM cut time — not in the slow scan — to avoid oscillation
        // caused by the broadcast-mixed SRT updating all cameras simultaneously.
        private string ReadLiveSpeakerFromTV(int screenIdx, System.Reflection.BindingFlags bf)
        {
            if (cachedVisionMixer == null) return null;
            var smallScreensField = cachedVisionMixer.GetType().GetField("smallScreens", bf);
            var smallScreens = smallScreensField?.GetValue(cachedVisionMixer) as System.Array;
            if (smallScreens == null || screenIdx >= smallScreens.Length) return null;
            object tv = smallScreens.GetValue(screenIdx);
            if (tv == null) return null;
            var readerField = tv.GetType().GetField("m_SRTDataReader", bf);
            object reader = readerField?.GetValue(tv);
            if (reader == null) return null;
            var currField = reader.GetType().GetField("m_CurrentSubtitleText", bf);
            string currentText = currField?.GetValue(reader) as string;
            return ExtractSpeakerFromText(currentText);
        }

        private IEnumerator ScanForCameraChangesCoroutine()
        {
            // Wait for the scene to settle before scanning.
            yield return new WaitForSeconds(2f);

            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            // currentScreen field on VisionMixer (0-indexed live camera).
            System.Reflection.FieldInfo currentScreenField = null;
            int slowTick = 0; // counts 0.2 s ticks; full lineup scan every 10 ticks (2 s)

            while (true)
            {
                // ── FAST: detect which camera is currently live and announce switches ─
                if (cachedVisionMixer != null)
                {
                    if (currentScreenField == null)
                        currentScreenField = cachedVisionMixer.GetType().GetField("currentScreen", bf);

                    if (currentScreenField != null)
                    {
                        int liveIdx = (int)currentScreenField.GetValue(cachedVisionMixer);
                        if (liveIdx >= 0 && liveIdx != lastLiveCamera)
                        {
                            lastLiveCamera = liveIdx;
                            int liveCam = liveIdx; // currentScreen is already 1-indexed
                            if (liveCam < 1 || liveCam > 4) { yield return new WaitForSeconds(0.2f); continue; }
                            // Suppress per-keypress announcements during headline phase.
                            // When H-clips are on cam 1/3/4, the SRT names are Jeremy (static)
                            // but the real content is A/B choices — announcing "Jeremy on camera 3"
                            // is false and misleading. The timed A/B announcement covers this phase.
                            if (IsInHeadlinePhase()) { yield return new WaitForSeconds(0.2f); continue; }
                            // Always query fresh — the cache may be stale after a segment
                            // transition and we want the actual person on screen right now.
                            string name = GetCameraAssignment(liveCam);
                            // Update cache with freshest data.
                            if (!string.IsNullOrEmpty(name) && name != "empty")
                                lastCameraAssignments[liveCam] = name;

                            // At cut time only: supplement the static name with the live
                            // current subtitle. Guest cameras return "Jeremy" from the static
                            // SRT (he introduces every segment), but the actual guest speaker
                            // (Julia, Peter) shows up in m_CurrentSubtitleText right now.
                            // Reading this only on a cut — not in the slow scan — prevents
                            // the broadcast-mixed SRT from causing speaker-change oscillation.
                            string liveSpeaker = ReadLiveSpeakerFromTV(liveIdx, bf);
                            if (!string.IsNullOrEmpty(liveSpeaker) && liveSpeaker != name)
                            {
                                Log("LIVE_CAM_SPK: cam=" + liveCam + " static=" + (name ?? "null") + " live=" + liveSpeaker);
                                name = liveSpeaker;
                            }

                            if (!string.IsNullOrEmpty(name) && name != "empty")
                            {
                                string msg = T("on_camera", name, liveCam);
                                Log("LIVE_CAM: cam=" + liveCam + " name=" + name);
                                Speak(msg);
                                // Suppress the slow-scan "X speaking." that would fire 2 s
                                // later for the same person — the cut already told the user.
                                lastBroadcastSpeaker = !string.IsNullOrEmpty(liveSpeaker)
                                    ? liveSpeaker : name;
                            }
                        }
                    }
                }

                // ── SLOW (every 2 s): full lineup scan for new people / segment changes ─
                slowTick++;
                if (slowTick >= 10)
                {
                    slowTick = 0;

                    // ── Segment transition detection ────────────────────────────────
                    // When currentScreenSetChangeIndex advances, a new interview/segment
                    // started. Reset so the upcoming cameras are announced as a fresh lineup.
                    int curSscIdx = ReadCurrentSscIdx();
                    if (curSscIdx >= 0 && lastSscIdx >= 0 && curSscIdx != lastSscIdx)
                    {
                        cameraLineupSpoken = false;
                        for (int i = 1; i <= 4; i++) lastCameraAssignments[i] = null;
                        Log("CAM_SEGMENT: ssc " + lastSscIdx + " → " + curSscIdx + " — resetting lineup");
                    }
                    if (curSscIdx >= 0) lastSscIdx = curSscIdx;

                    // ── Clock state machine: thresholds + ad-break detection ─────────
                    bool clockRunning = IsClockRunning();
                    if (clockRunning && !_clockWasRunning)
                    {
                        // Clock just started (or restarted after ad break) — seed _lastClockTime
                        // to current value so threshold checks only fire when clock CROSSES them,
                        // not when the broadcast starts already below them.
                        _lastClockTime = GetRawClockTime();
                        _clockWasRunning = true;
                        Log("CLOCK_STARTED: t=" + _lastClockTime);
                    }
                    else if (!clockRunning && _clockWasRunning)
                    {
                        // Clock just stopped → ad break.
                        _clockWasRunning = false;
                        AnnounceAdBreak();
                    }
                    else if (clockRunning)
                    {
                        float clockNow = GetRawClockTime();
                        float[] thresholds = new float[] { 120f, 60f, 30f, 10f };
                        string[] thLabels  = new string[] { "2 minutes", "1 minute", "30 seconds", "10 seconds" };
                        for (int ti = 0; ti < thresholds.Length; ti++)
                        {
                            if (!_clockThresholdFired[ti]
                                && clockNow <= thresholds[ti]
                                && _lastClockTime > thresholds[ti])
                            {
                                _clockThresholdFired[ti] = true;
                                Speak(thLabels[ti] + " remaining.");
                                Log("CLOCK_THRESHOLD: " + thLabels[ti]);
                            }
                        }
                        _lastClockTime = clockNow;
                    }

                    // Collect static assignments for all four cameras.
                    string[] current = new string[5];
                    int populated = 0;
                    for (int i = 1; i <= 4; i++)
                    {
                        string a = GetCameraAssignment(i);
                        if (!string.IsNullOrEmpty(a) && a != "empty")
                        {
                            current[i] = a;
                            populated++;
                        }
                    }

                    // ── Broadcast speaker tracker ───────────────────────────────────
                    // Cameras 2–4 share a broadcast-mixed SRT: m_CurrentSubtitleText is
                    // the same on all of them and cannot identify which physical camera
                    // holds Julia vs. Peter. Instead we use it to announce WHO IS SPEAKING
                    // in the broadcast so the user can orient themselves before cutting.
                    if (!srtDiagDone)
                        Log("CLIPS: c1=" + (cameraClipSourceNames[1] ?? "") + " c2=" + (cameraClipSourceNames[2] ?? "")
                            + " c3=" + (cameraClipSourceNames[3] ?? "") + " c4=" + (cameraClipSourceNames[4] ?? ""));

                    if (populated > 0)
                    {
                        // First time cameras have content: speak the full lineup.
                        if (!cameraLineupSpoken)
                        {
                            cameraLineupSpoken = true;
                            for (int i = 1; i <= 4; i++) lastCameraAssignments[i] = current[i];

                            var byTitle = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<int>>();
                            for (int i = 1; i <= 4; i++)
                            {
                                if (string.IsNullOrEmpty(current[i])) continue;
                                if (!byTitle.ContainsKey(current[i]))
                                    byTitle[current[i]] = new System.Collections.Generic.List<int>();
                                byTitle[current[i]].Add(i);
                            }
                            var sb = new System.Text.StringBuilder();
                            foreach (var kv in byTitle) sb.Append(FormatCameraGroup(kv.Key, kv.Value)).Append(" ");
                            string lineup = sb.ToString().Trim();
                            Log("CAM_LINEUP: " + lineup);
                            Speak(lineup);
                        }
                        else
                        {
                            // Detect per-camera content changes (segment/person switch).
                            var changes = new System.Collections.Generic.Dictionary<string, System.Collections.Generic.List<int>>();
                            bool anyChange = false;
                            for (int i = 1; i <= 4; i++)
                            {
                                string prev = lastCameraAssignments[i];
                                string now  = current[i];
                                // VHS/ad cameras: GetCameraAssignment returns null (myVideo is null for VHS
                                // containers) but hasContent=true on the VisionMixer button. Promote null→"__ad__"
                                // BEFORE the equality check so we catch the empty→ad transition.
                                if (string.IsNullOrEmpty(now) && GetVisionMixerCameraHasContent(i))
                                    now = "__ad__";
                                if (now == prev) continue;
                                if (now == "__ad__")
                                {
                                    lastCameraAssignments[i] = "__ad__";
                                    Log("AD_CAM: cam=" + i);
                                    Speak("Ad on camera " + i + ". Switch to camera " + i + ".");
                                    continue;
                                }
                                if (string.IsNullOrEmpty(now))
                                {
                                    lastCameraAssignments[i] = null;
                                    lastCameraClipNames[i] = null;
                                    continue;
                                }
                                lastCameraAssignments[i] = now;
                                anyChange = true;
                                Log("CAM_CHANGE: cam=" + i + " was=" + (prev ?? "empty") + " now=" + now);
                                if (!changes.ContainsKey(now))
                                    changes[now] = new System.Collections.Generic.List<int>();
                                changes[now].Add(i);
                            }
                            // Segment changed — reset diagnostic and speaker flags so the new
                            // segment's first speaker gets announced fresh.
                            if (anyChange) { srtDiagDone = false; lastBroadcastSpeaker = null; }
                            foreach (var kv in changes)
                                Speak(FormatCameraGroup(kv.Key, kv.Value));
                        }
                    }
                }

                yield return new WaitForSeconds(0.2f);
            }
        }

        // Formats a grouped camera announcement.
        // e.g. "Jeremy" + [1]   → "Jeremy, camera 1."
        //      "Studio" + [1,2] → "Studio, cameras 1 and 2."
        //      "Studio" + [1,2,3,4] → "Studio, all cameras."
        private static string FormatCameraGroup(string title, System.Collections.Generic.List<int> cams)
        {
            if (cams.Count == 4) return title + ", all cameras.";
            if (cams.Count == 1) return title + ", camera " + cams[0] + ".";
            var sb = new System.Text.StringBuilder(title + ", cameras ");
            for (int i = 0; i < cams.Count; i++)
            {
                if (i > 0 && i == cams.Count - 1) sb.Append(" and ");
                else if (i > 0) sb.Append(", ");
                sb.Append(cams[i]);
            }
            sb.Append(".");
            return sb.ToString();
        }

        // Converts a raw VideoName into a brief person/shot label.
        // VideoNames follow the pattern "[Segment] [PersonOrShot]" (after stripping
        // the episode prefix and trailing camera number).
        // e.g. "01-01 Blunderclatch Interview Jeremy Camera 01" → "Jeremy"
        //      "01-01 Headlines Camera 01" → "Headlines"  (single word, kept as-is)
        //      "01-01 Acceptance Speech Studio" → "Studio"
        private static string CleanCameraTitle(string raw)
        {
            if (string.IsNullOrEmpty(raw)) return raw;
            // Strip leading "NN-NN " episode/day code
            string s = System.Text.RegularExpressions.Regex.Replace(raw.Trim(), @"^\d+-\d+\s+", "");
            // Strip trailing " Camera 0*N"
            s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+[Cc]amera\s+\d+$", "").Trim();
            // The last word is the person or shot type; the rest is the segment name.
            // e.g. "Blunderclatch Interview Jeremy" → "Jeremy"
            int lastSpace = s.LastIndexOf(' ');
            if (lastSpace >= 0) s = s.Substring(lastSpace + 1);
            return s;
        }

        // Returns who/what is on camera 1–4 by walking the VisionMixer component chain.
        // Chain: VisionMixer.GetActiveScreenAtCameraIndex(N) → Television.myVideo → VideoClipContainer fields
        private MonoBehaviour cachedVisionMixer = null;

        // SequenceController holds the current sequence and which ScreenChangeOption is
        // active per camera screen. m_DisplayName on each option is the authoritative
        // person/label name ("Julia", "Peter") — more reliable than VideoClip asset names.
        private MonoBehaviour cachedSequenceController = null;
        // One-shot diagnostic: log SequenceController failure reason once per scene.
        private bool seqCtrlDiagDone = false;

        private string GetCameraAssignment(int cameraNumber)
        {
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            // Cache the VisionMixer component (it lives for the whole broadcast scene).
            if (cachedVisionMixer == null || !cachedVisionMixer.gameObject.activeInHierarchy)
            {
                cachedVisionMixer = null;
                var mixerGO = GameObject.Find("Vision Mixer");
                if (mixerGO == null) return "empty";
                foreach (var mb in mixerGO.GetComponentsInChildren<MonoBehaviour>())
                    if (mb.GetType().Name == "VisionMixer") { cachedVisionMixer = mb; break; }
            }
            if (cachedVisionMixer == null) return "empty";

            // Check VisionMixerButton.hasContent for this camera number.
            var buttonsField = cachedVisionMixer.GetType().GetField("myVisionMixerButtons", bf);
            if (buttonsField != null)
            {
                var arr = buttonsField.GetValue(cachedVisionMixer) as System.Array;
                if (arr != null)
                {
                    foreach (var elem in arr)
                    {
                        var btnMB = elem as MonoBehaviour;
                        if (btnMB == null) continue;
                        var idField = btnMB.GetType().GetField("myID", bf);
                        if (idField == null || (int)idField.GetValue(btnMB) != cameraNumber) continue;
                        var hcField = btnMB.GetType().GetField("hasContent", bf);
                        if (hcField != null && !(bool)hcField.GetValue(btnMB)) return "empty";
                        break;
                    }
                }
            }

            // GetActiveScreenAtCameraIndex(cameraNumber - 1) → Television MonoBehaviour
            var getScreen = cachedVisionMixer.GetType().GetMethod("GetActiveScreenAtCameraIndex");
            if (getScreen == null) return "empty";

            object screenObj;
            try { screenObj = getScreen.Invoke(cachedVisionMixer, new object[] { cameraNumber - 1 }); }
            catch { return "empty"; }
            if (screenObj == null) return "empty";

            // Handle int return (screen index) → look up in smallScreens array
            MonoBehaviour screenMB = screenObj as MonoBehaviour;
            if (screenMB == null && screenObj is int)
            {
                var smallField = cachedVisionMixer.GetType().GetField("smallScreens", bf);
                if (smallField != null)
                {
                    var screens = smallField.GetValue(cachedVisionMixer) as System.Array;
                    int idx = (int)screenObj;
                    if (screens != null && idx >= 0 && idx < screens.Length)
                        screenMB = screens.GetValue(idx) as MonoBehaviour;
                }
            }
            if (screenMB == null) return "empty";

            // Television.myVideo → IVideoContainer (VideoClipContainer)
            var videoField = screenMB.GetType().GetField("myVideo", bf);
            if (videoField == null) return "empty";
            object vc = videoField.GetValue(screenMB);
            if (vc == null) return "empty";

            // Collect both VideoInfo.VideoName and VideoSource.name — they often match,
            // but VideoSource (the raw VideoClip asset) sometimes has more specific naming
            // (e.g. includes a person's name) that VideoInfo.VideoName normalises away.
            string videoName = null;
            string sourceName = null;

            var videoInfoProp = vc.GetType().GetProperty("VideoInfo", bf);
            if (videoInfoProp != null)
            {
                object videoInfo;
                try { videoInfo = videoInfoProp.GetValue(vc, null); } catch { videoInfo = null; }
                if (videoInfo != null)
                {
                    var videoNameProp = videoInfo.GetType().GetProperty("VideoName", bf);
                    try { videoName = videoNameProp?.GetValue(videoInfo, null) as string; } catch { }
                }
            }

            UnityEngine.Object playingClip = null;
            var videoSrcProp = vc.GetType().GetProperty("VideoSource", bf);
            if (videoSrcProp != null)
            {
                try { playingClip = videoSrcProp.GetValue(vc, null) as UnityEngine.Object; } catch { }
                if (playingClip != null) sourceName = playingClip.name;
            }

            // Store the raw source clip name for the subtitle speaker correlator.
            cameraClipSourceNames[cameraNumber] = sourceName ?? videoName;

            // USER OVERRIDE: check NFBAccessibility.cfg cam_override entries.
            // Derive the segment prefix from the SRT text asset name (e.g. "01-03 Acceptance Speech...")
            // which encodes the day/segment number reliably. Fall back to the video clip name.
            if (_cameraOverrides != null)
            {
                string srtAssetName = null;
                var readerField2 = screenMB.GetType().GetField("m_SRTDataReader", bf);
                object reader2 = readerField2?.GetValue(screenMB);
                if (reader2 != null)
                {
                    var srtDataField2 = reader2.GetType().GetField("m_SRTData", bf);
                    object srtData2 = srtDataField2?.GetValue(reader2);
                    if (srtData2 != null)
                    {
                        var taField2 = srtData2.GetType().GetField("m_SRTTextAsset", bf);
                        object ta2 = taField2?.GetValue(srtData2);
                        if (ta2 is UnityEngine.Object uo2) srtAssetName = uo2.name;
                    }
                }
                string segBase = !string.IsNullOrEmpty(srtAssetName) ? srtAssetName
                               : (cameraClipSourceNames[cameraNumber] ?? "");
                string segPrefix = segBase.Length >= 5 ? segBase.Substring(0, 5) : segBase;
                Log("CAM_OVR_LOOKUP: cam=" + cameraNumber + " prefix='" + segPrefix + "' srt=" + (srtAssetName ?? "null"));
                System.Collections.Generic.Dictionary<int, string> segOvr;
                if (_cameraOverrides.TryGetValue(segPrefix, out segOvr))
                {
                    string ovrName;
                    if (segOvr.TryGetValue(cameraNumber, out ovrName))
                    {
                        Log("CAM_TITLE: cam=" + cameraNumber + " override=" + ovrName
                            + " (cfg seg=" + segPrefix + ")");
                        return ovrName;
                    }
                }
            }

            // PRIMARY: SequenceController SSC-index approach — works once broadcast is live.
            string scName = GetDisplayNameFromSequenceController(cameraNumber);
            if (!string.IsNullOrEmpty(scName))
            {
                Log("CAM_TITLE: cam=" + cameraNumber + " sc=" + scName);
                return scName;
            }

            // SECONDARY: Clip-matching — walk all ScreenSetChange options in the SequenceData
            // and find which ScreenChangeOption's VideoClip matches what the VisionMixer is playing.
            // Works during pre-roll / headline phase when SSC index is still -1.
            if (playingClip != null)
            {
                string matchName = GetDisplayNameByClipMatch(playingClip);
                if (!string.IsNullOrEmpty(matchName))
                {
                    Log("CAM_TITLE: cam=" + cameraNumber + " match=" + matchName);
                    return matchName;
                }
            }

            // TERTIARY: SRT subtitle data — SequenceData.m_SRTDatas[cameraIndex] has speaker-
            // prefixed subtitle text ("Julia: ..."). This is the main fallback for tutorial
            // sequences, which have zero ScreenSetChanges but do carry SRT assets per screen.
            string srtName = GetSpeakerFromSRTData(cameraNumber);
            if (!string.IsNullOrEmpty(srtName))
            {
                Log("CAM_TITLE: cam=" + cameraNumber + " srt=" + srtName);
                return srtName;
            }

            // FALLBACK: derive a name from the VideoClip asset name or VideoInfo.VideoName.
            string cleanA = string.IsNullOrEmpty(videoName) ? null : CleanCameraTitle(videoName);
            string cleanB = string.IsNullOrEmpty(sourceName) ? null : CleanCameraTitle(sourceName);

            string best;
            if (cleanA == null && cleanB == null) { Log("CAM_NO_TITLE: cam=" + cameraNumber); return "empty"; }
            if (cleanA == null) best = cleanB;
            else if (cleanB == null) best = cleanA;
            else best = cleanA.Length >= cleanB.Length ? cleanA : cleanB;

            Log("CAM_TITLE: cam=" + cameraNumber + " clean=" + best
                + (sourceName != null && sourceName != videoName ? " | src=" + CleanCameraTitle(sourceName) : ""));
            return best;
        }

        // Queries the game's SequenceController for the authoritative display name of
        // whatever is on camera `cameraNumber` (1–4) right now.
        // Returns null on failure (caller falls back to VideoClip asset names).
        private string GetDisplayNameFromSequenceController(int cameraNumber)
        {
            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            // Cache the SequenceController MonoBehaviour.
            if (cachedSequenceController == null || !cachedSequenceController.gameObject.activeInHierarchy)
            {
                cachedSequenceController = null;
                foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                {
                    if (mb != null && mb.GetType().Name == "SequenceController"
                        && mb.gameObject.activeInHierarchy)
                    { cachedSequenceController = mb; break; }
                }
                if (!seqCtrlDiagDone)
                    Log("SEQ_CTRL_FIND: " + (cachedSequenceController != null ? "found" : "NOT FOUND"));
            }
            if (cachedSequenceController == null) { seqCtrlDiagDone = true; return null; }

            // Guard: only read data once the sequence has actually started playing.
            var startedField = cachedSequenceController.GetType().GetField("sequenceStarted", bf);
            bool started = startedField != null && (bool)startedField.GetValue(cachedSequenceController);
            if (!started)
            {
                if (!seqCtrlDiagDone) Log("SEQ_CTRL_WAIT: sequenceStarted=false");
                return null;
            }

            // mySequence [SequenceData]
            var seqField = cachedSequenceController.GetType().GetField("mySequence", bf);
            object seq = seqField != null ? seqField.GetValue(cachedSequenceController) : null;
            if (seq == null)
            {
                if (!seqCtrlDiagDone) Log("SEQ_CTRL_ERR: mySequence is null");
                seqCtrlDiagDone = true; return null;
            }

            // currentScreenSetChangeIndex is -1 during headlines/pre-roll.
            // Fall back to currentPreparedScreenSetChangeIndex in that case — it holds
            // the index of the screen set change already loaded into the VisionMixer.
            var sscIdxField = cachedSequenceController.GetType().GetField("currentScreenSetChangeIndex", bf);
            if (sscIdxField == null)
            {
                if (!seqCtrlDiagDone) Log("SEQ_CTRL_ERR: currentScreenSetChangeIndex field missing");
                seqCtrlDiagDone = true; return null;
            }
            int sscIdx = (int)sscIdxField.GetValue(cachedSequenceController);
            if (sscIdx < 0)
            {
                var prepField = cachedSequenceController.GetType()
                    .GetField("currentPreparedScreenSetChangeIndex", bf);
                if (prepField != null) sscIdx = (int)prepField.GetValue(cachedSequenceController);
            }
            // Both indices still -1: sequence hasn't reached ScreenSetChange phase yet.
            // Return null silently so the caller retries next scan cycle.
            if (sscIdx < 0) return null;

            // Prefer the ScreenChangesScreenOptionIndexesCache property — it is populated
            // by PrepareScreenSetChange() and reflects what the VisionMixer is showing even
            // before StartPreparedScreenSetChange() has been called.
            System.Collections.IList optIndexes = null;
            var cacheProp = cachedSequenceController.GetType()
                .GetProperty("ScreenChangesScreenOptionIndexesCache", bf);
            if (cacheProp != null)
            {
                try { optIndexes = cacheProp.GetValue(cachedSequenceController, null) as System.Collections.IList; }
                catch { }
                if (!seqCtrlDiagDone)
                    Log("SEQ_CTRL_CACHE: " + (optIndexes != null ? "count=" + optIndexes.Count : "null"));
            }

            // Second attempt: call GetScreenSetChangeOptionIndexes(sscIdx).
            if (optIndexes == null)
            {
                var getOptIdxMethod = cachedSequenceController.GetType()
                    .GetMethod("GetScreenSetChangeOptionIndexes", bf);
                if (getOptIdxMethod != null)
                {
                    try { optIndexes = getOptIdxMethod.Invoke(cachedSequenceController, new object[] { sscIdx })
                                       as System.Collections.IList; }
                    catch (Exception ex)
                    {
                        string inner = ex.InnerException != null ? ex.InnerException.Message : ex.Message;
                        if (!seqCtrlDiagDone)
                            Log("SEQ_CTRL_ERR: GetScreenSetChangeOptionIndexes ssc=" + sscIdx + " threw: " + inner);
                    }
                }
            }

            // Third attempt: read m_ScreenSetChangesScreenOptionIndexesPlayed[sscIdx] directly.
            if (optIndexes == null)
            {
                var playedField = cachedSequenceController.GetType()
                    .GetField("m_ScreenSetChangesScreenOptionIndexesPlayed", bf);
                if (playedField != null)
                {
                    var played = playedField.GetValue(cachedSequenceController) as System.Collections.IList;
                    if (played != null && sscIdx < played.Count)
                        optIndexes = played[sscIdx] as System.Collections.IList;
                    if (!seqCtrlDiagDone)
                        Log("SEQ_CTRL_PLAYED: count=" + (played != null ? played.Count.ToString() : "null")
                            + " ssc=" + sscIdx + " got=" + (optIndexes != null ? "count=" + optIndexes.Count : "null"));
                }
            }

            if (optIndexes == null)
            {
                if (!seqCtrlDiagDone) Log("SEQ_CTRL_ERR: all opt-index sources null for ssc=" + sscIdx);
                seqCtrlDiagDone = true; return null;
            }

            int screenIdx = cameraNumber - 1;
            if (screenIdx < 0 || screenIdx >= optIndexes.Count)
            {
                if (!seqCtrlDiagDone)
                    Log("SEQ_CTRL_ERR: screenIdx=" + screenIdx + " out of range (count=" + optIndexes.Count + ") ssc=" + sscIdx);
                seqCtrlDiagDone = true; return null;
            }
            int optIdx = (int)optIndexes[screenIdx];

            // Only log the diagnostic once per scene (after we have valid ssc/opt data).
            if (!seqCtrlDiagDone)
            {
                seqCtrlDiagDone = true;
                var allOpts = new System.Text.StringBuilder("SEQ_CTRL_OK: ssc=" + sscIdx + " optCount=" + optIndexes.Count + " opts=[");
                for (int k = 0; k < optIndexes.Count; k++) { if (k > 0) allOpts.Append(","); allOpts.Append(optIndexes[k]); }
                allOpts.Append("]");
                Log(allOpts.ToString());
            }

            // mySequence.GetScreenChangeOption(sscIdx, screenIdx, optIdx) → ScreenChangeOption
            var getOptMethod = seq.GetType().GetMethod(
                "GetScreenChangeOption", bf, null,
                new System.Type[] { typeof(int), typeof(int), typeof(int) }, null);
            if (getOptMethod == null) return null;

            object opt;
            try { opt = getOptMethod.Invoke(seq, new object[] { sscIdx, screenIdx, optIdx }); }
            catch { return null; }
            if (opt == null) return null;

            // m_DisplayName [String]
            var dispField = opt.GetType().GetField("m_DisplayName", bf);
            string displayName = dispField?.GetValue(opt) as string;

            if (string.IsNullOrWhiteSpace(displayName))
            {
                var getDispMethod = opt.GetType().GetMethod("GetDisplayName", bf);
                if (getDispMethod != null)
                    try { displayName = getDispMethod.Invoke(opt, null) as string; } catch { }
            }

            if (string.IsNullOrWhiteSpace(displayName)) return null;
            displayName = displayName.Trim();

            Log("SEQ_CTRL: cam=" + cameraNumber + " ssc=" + sscIdx
                + " screen=" + screenIdx + " opt=" + optIdx + " name=" + displayName);
            return displayName;
        }

        // Walks every ScreenSetChange → ScreenChange → ScreenChangeOption in the current
        // SequenceData and returns the m_DisplayName of whichever option's m_ScreenVideoClip
        // matches `targetClip`. Works during the pre-roll / headline phase when the
        // SequenceController's currentScreenSetChangeIndex is still -1.
        // Returns null if no match is found (or SequenceController not ready).
        private bool clipMatchDumpDone = false; // one-shot structure dump per scene
        private bool srtDiagDone = false;       // one-shot SRT diagnostic per scene
        private string GetDisplayNameByClipMatch(UnityEngine.Object targetClip)
        {
            if (cachedSequenceController == null || targetClip == null) return null;

            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            var seqField = cachedSequenceController.GetType().GetField("mySequence", bf);
            object seq = seqField != null ? seqField.GetValue(cachedSequenceController) : null;
            if (seq == null) return null;

            var sscListField = seq.GetType().GetField("m_ScreenSetChanges", bf);
            var sscList = sscListField != null ? sscListField.GetValue(seq) as System.Collections.IList : null;
            if (sscList == null) return null;

            // One-shot dump: log first option's display name per camera for first 3 SSCs.
            if (!clipMatchDumpDone)
            {
                clipMatchDumpDone = true;
                var dump = new System.Text.StringBuilder("CLIP_DUMP: sscCount=" + sscList.Count + " | ");
                int dumpLimit = System.Math.Min(3, sscList.Count);
                for (int si = 0; si < dumpLimit; si++)
                {
                    object ssc = sscList[si];
                    var scListField = ssc.GetType().GetField("m_ScreenChanges", bf);
                    var scList = scListField != null ? scListField.GetValue(ssc) as System.Collections.IList : null;
                    if (scList == null) { dump.Append("ssc" + si + "=noScreenChanges "); continue; }
                    dump.Append("ssc" + si + "[");
                    for (int ci = 0; ci < scList.Count; ci++)
                    {
                        object sc = scList[ci];
                        var optsField = sc.GetType().GetField("m_ScreenChangeOptions", bf);
                        var opts = optsField != null ? optsField.GetValue(sc) as System.Collections.IList : null;
                        if (opts == null || opts.Count == 0) { dump.Append("c" + ci + "=? "); continue; }
                        object opt0 = opts[0];
                        var dnf = opt0.GetType().GetField("m_DisplayName", bf);
                        string dn = dnf != null ? dnf.GetValue(opt0) as string : null;
                        var avdf = opt0.GetType().GetField("m_AVData", bf);
                        object avd = avdf != null ? avdf.GetValue(opt0) : null;
                        var cvf = avd != null ? avd.GetType().GetField("m_ScreenVideoClip", bf) : null;
                        var cv = cvf != null ? cvf.GetValue(avd) as UnityEngine.Object : null;
                        dump.Append("c" + ci + "='" + (dn ?? "?") + "'/" + (cv != null ? cv.name : "noClip") + " ");
                    }
                    dump.Append("] ");
                }
                Log(dump.ToString());
            }

            // Scan all SSCs for a clip match.
            foreach (object ssc in sscList)
            {
                var scListField = ssc.GetType().GetField("m_ScreenChanges", bf);
                var scList = scListField != null ? scListField.GetValue(ssc) as System.Collections.IList : null;
                if (scList == null) continue;

                foreach (object sc in scList)
                {
                    var optsField = sc.GetType().GetField("m_ScreenChangeOptions", bf);
                    var opts = optsField != null ? optsField.GetValue(sc) as System.Collections.IList : null;
                    if (opts == null) continue;

                    foreach (object opt in opts)
                    {
                        var avdField = opt.GetType().GetField("m_AVData", bf);
                        object avd = avdField != null ? avdField.GetValue(opt) : null;
                        if (avd == null) continue;

                        var clipField = avd.GetType().GetField("m_ScreenVideoClip", bf);
                        var clip = clipField != null ? clipField.GetValue(avd) as UnityEngine.Object : null;
                        if (clip == null || clip != targetClip) continue;

                        var dnField = opt.GetType().GetField("m_DisplayName", bf);
                        string dn = dnField != null ? dnField.GetValue(opt) as string : null;
                        if (!string.IsNullOrWhiteSpace(dn)) return dn.Trim();
                    }
                }
            }
            return null;
        }

        // Returns the speaker name for `cameraNumber` by reading the SRT data that the
        // Television has been prepared with for that screen.  This is more accurate than
        // reading SequenceData.m_SRTDatas[] because PrepareScreen() passes the specific
        // SRT asset for the current segment/screen-set, so it updates when segments change.
        //
        // Access chain:
        //   VisionMixer.smallScreens[camIdx] → Television
        //   Television.m_SRTDataReader       → SRTDataReader
        //   SRTDataReader.m_SRTData          → SRTData
        //   SRTData.m_SubtitleDatas[0].m_Text → "Julia: hello..."  (parse speaker)
        //
        // Falls back to SequenceData.m_SRTDatas[camIdx] when Television path fails.
        private string GetSpeakerFromSRTData(int cameraNumber)
        {
            if (cachedVisionMixer == null) return null;

            var bf = System.Reflection.BindingFlags.Public
                   | System.Reflection.BindingFlags.NonPublic
                   | System.Reflection.BindingFlags.Instance;

            int screenIdx = cameraNumber - 1;

            // ── PRIMARY: Television → SRTDataReader → SRTData ──────────────────
            object srtDataFromTV = null;
            object tvSRTReader   = null; // kept in scope for the current-subtitle check below
            var smallScreensField = cachedVisionMixer.GetType().GetField("smallScreens", bf);
            var smallScreens = smallScreensField?.GetValue(cachedVisionMixer) as System.Array;
            if (smallScreens != null && screenIdx < smallScreens.Length)
            {
                object tv = smallScreens.GetValue(screenIdx);
                if (tv != null)
                {
                    var readerField = tv.GetType().GetField("m_SRTDataReader", bf);
                    tvSRTReader     = readerField?.GetValue(tv);
                    if (tvSRTReader != null)
                    {
                        var srtField = tvSRTReader.GetType().GetField("m_SRTData", bf);
                        srtDataFromTV = srtField?.GetValue(tvSRTReader);
                    }
                }
            }

            // NOTE: m_CurrentSubtitleText is intentionally NOT used for camera identity.
            // The SRT files are broadcast-level mixed transcripts: when Julia speaks, ALL
            // cameras' SRTDataReaders show "Julia:" simultaneously, making every camera
            // appear to be Julia. Camera identity uses only the first subtitle (who this
            // camera is set up for). Real-time speaker detection is in ScanSubtitleSpeaker.

            string speaker = SpeakerFromSRTDataObject(srtDataFromTV, bf);
            if (!string.IsNullOrEmpty(speaker))
            {
                if (!srtDiagDone)
                {
                    var taFA = srtDataFromTV?.GetType().GetField("m_SRTTextAsset", bf);
                    object taA = taFA?.GetValue(srtDataFromTV);
                    string assetNm = taA is UnityEngine.Object uoZ ? uoZ.name : "null";
                    Log("SRT: cam=" + cameraNumber + " speaker=" + speaker + " asset=" + assetNm + " (TV reader)");
                }
                return speaker;
            }

            // ── FALLBACK: SequenceData.m_SRTDatas[screenIdx] ───────────────────
            if (cachedSequenceController == null) return null;

            var seqField2 = cachedSequenceController.GetType().GetField("mySequence", bf);
            object seq = seqField2?.GetValue(cachedSequenceController);
            if (seq == null) return null;

            var srtDatasField = seq.GetType().GetField("m_SRTDatas", bf);
            var srtDatas = srtDatasField?.GetValue(seq) as System.Array;

            // One-shot diagnostic on the fallback array.
            if (!srtDiagDone)
            {
                srtDiagDone = true;
                int len = srtDatas != null ? srtDatas.Length : 0;
                var dump = new System.Text.StringBuilder("SRT_DUMP(seq): count=" + len + " | ");
                for (int i = 0; i < System.Math.Min(4, len); i++)
                {
                    object sd = srtDatas.GetValue(i);
                    if (sd == null) { dump.Append("[" + i + "]=null "); continue; }
                    var taField3 = sd.GetType().GetField("m_SRTTextAsset", bf);
                    object ta3   = taField3?.GetValue(sd);
                    string taName = ta3 is UnityEngine.Object uoX ? uoX.name : "null";
                    string sp = SpeakerFromSRTDataObject(sd, bf);
                    dump.Append("[" + i + "] asset=" + taName + " speaker=" + (sp ?? "?") + " | ");
                }
                Log(dump.ToString());
            }

            if (srtDatas == null || screenIdx >= srtDatas.Length) return null;
            object srtDataSeq = srtDatas.GetValue(screenIdx);
            speaker = SpeakerFromSRTDataObject(srtDataSeq, bf);
            if (!string.IsNullOrEmpty(speaker))
                Log("SRT: cam=" + cameraNumber + " speaker=" + speaker + " (seq fallback)");
            return speaker;
        }

        // Reads the first subtitle text from an SRTData object and extracts a speaker prefix.
        private string SpeakerFromSRTDataObject(object srtData, System.Reflection.BindingFlags bf)
        {
            if (srtData == null) return null;

            // Try m_SubtitleDatas list.
            var subDatasField = srtData.GetType().GetField("m_SubtitleDatas", bf);
            var subList = subDatasField?.GetValue(srtData) as System.Collections.IList;
            if (subList != null && subList.Count > 0)
            {
                var first = subList[0];
                var tf = first?.GetType().GetField("m_Text", bf);
                string text = tf != null ? tf.GetValue(first) as string : null;
                string speaker = ExtractSpeakerFromText(text);
                if (!string.IsNullOrEmpty(speaker)) return speaker;
            }

            // Try raw TextAsset SRT content.
            var taField = srtData.GetType().GetField("m_SRTTextAsset", bf);
            object textAsset = taField?.GetValue(srtData);
            if (textAsset != null)
            {
                var textProp = textAsset.GetType().GetProperty("text", bf);
                string content = null;
                try { content = textProp?.GetValue(textAsset, null) as string; } catch { }
                if (!string.IsNullOrEmpty(content))
                {
                    foreach (var rawLine in content.Split('\n'))
                    {
                        string line = rawLine.Trim();
                        if (string.IsNullOrEmpty(line) || line.Contains("-->")) continue;
                        long dummy;
                        if (long.TryParse(line, out dummy)) continue;
                        string sp = ExtractSpeakerFromText(line);
                        if (!string.IsNullOrEmpty(sp)) return sp;
                        break;
                    }
                }
            }
            return null;
        }

        // Returns true if VisionMixerButton.hasContent is true for the given camera slot.
        // Used to detect VHS/ad content that GetCameraAssignment can't name (myVideo is null).
        private bool GetVisionMixerCameraHasContent(int cameraNumber)
        {
            if (cachedVisionMixer == null) return false;
            var buttonsField = cachedVisionMixer.GetType().GetField("myVisionMixerButtons", _bf);
            if (buttonsField == null) return false;
            var arr = buttonsField.GetValue(cachedVisionMixer) as System.Array;
            if (arr == null) return false;
            foreach (var elem in arr)
            {
                var btnMB = elem as MonoBehaviour;
                if (btnMB == null) continue;
                var idField = btnMB.GetType().GetField("myID", _bf);
                if (idField == null || (int)idField.GetValue(btnMB) != cameraNumber) continue;
                var hcField = btnMB.GetType().GetField("hasContent", _bf);
                return hcField != null && (bool)hcField.GetValue(btnMB);
            }
            return false;
        }

        // Reads currentScreenSetChangeIndex from the cached SequenceController.
        // Used to detect segment transitions without the full GetDisplayNameFromSequenceController overhead.
        private int ReadCurrentSscIdx()
        {
            if (cachedSequenceController == null) return -1;
            var f = cachedSequenceController.GetType().GetField("currentScreenSetChangeIndex", _bf);
            if (f == null) return -1;
            try { return (int)f.GetValue(cachedSequenceController); } catch { return -1; }
        }

        private bool _clockDiagDone = false;

        // Ensures cachedBackWallClock is populated. Returns true if found.
        private bool FindBackWallClock()
        {
            if (cachedBackWallClock != null && cachedBackWallClock.gameObject.activeInHierarchy)
                return true;
            cachedBackWallClock = null;
            _clockDiagDone = false;
            foreach (var mb in FindObjectsOfType<MonoBehaviour>())
                if (mb.GetType().Name == "BackWallClock" && mb.gameObject.activeInHierarchy)
                { cachedBackWallClock = mb; break; }
            return cachedBackWallClock != null;
        }

        private bool IsClockRunning()
        {
            if (!FindBackWallClock()) return false;
            var f = cachedBackWallClock.GetType().GetField("isRunning", _bf);
            try { return f != null && (bool)f.GetValue(cachedBackWallClock); } catch { return false; }
        }

        private float GetRawClockTime()
        {
            if (!FindBackWallClock()) return 0f;
            var t = cachedBackWallClock.GetType();
            float val = 0f;
            var dtf = t.GetField("displayClockTime", _bf);
            if (dtf != null) try { val = (float)dtf.GetValue(cachedBackWallClock); } catch { }
            if (val <= 0f)
            {
                var mf = t.GetField("minutes", _bf);
                var sf = t.GetField("seconds", _bf);
                if (mf != null && sf != null)
                    try { val = (float)mf.GetValue(cachedBackWallClock) * 60f + (float)sf.GetValue(cachedBackWallClock); } catch { }
            }
            if (!_clockDiagDone) { _clockDiagDone = true; Log("CLOCK_FOUND: running=" + IsClockRunning() + " displayClockTime=" + val); }
            return val;
        }

        // Called when the broadcast clock stops — signals the start of an ad break.
        // Scans VisionMixerButton.hasContent to find which camera the ad is on.
        private void AnnounceAdBreak()
        {
            int adCam = -1;
            for (int i = 1; i <= 4; i++)
                if (GetVisionMixerCameraHasContent(i)) { adCam = i; break; }
            Log("AD_BREAK: cam=" + adCam);
            if (adCam >= 0)
                Speak("Ad break. Switch to camera " + adCam + ".");
            else
                Speak("Ad break.");
        }

        // Speaks the current broadcast clock time (called by F6).
        private void SpeakClockTime()
        {
            float t = GetRawClockTime();
            if (t <= 0f) { Speak("Clock not found."); return; }
            int totalSec = Mathf.RoundToInt(t);
            if (totalSec < 0) totalSec = 0;
            int mins = totalSec / 60;
            int secs = totalSec % 60;
            string msg;
            if (mins > 0)
                msg = mins + " minute" + (mins == 1 ? "" : "s") + " " + secs + " second" + (secs == 1 ? "" : "s") + " remaining.";
            else
                msg = secs + " second" + (secs == 1 ? "" : "s") + " remaining.";
            Log("CLOCK_READ: " + msg);
            Speak(msg);
        }

        // Returns true when H-clips (headline intro / choice clips) are loaded on the cameras.
        // During this phase, per-keypress LIVE_CAM announcements are suppressed because the
        // static SRT name (e.g. "Jeremy") does not describe the A/B choice content on cam 3/4.
        private bool IsInHeadlinePhase()
        {
            for (int i = 1; i <= 4; i++)
            {
                string c = cameraClipSourceNames[i];
                if (!string.IsNullOrEmpty(c) && c.Length > 0 && (c[0] == 'H' || c[0] == 'h'))
                    return true;
            }
            return false;
        }

        // Common English words that are never person names.
        private static readonly System.Collections.Generic.HashSet<string> _notAName =
            new System.Collections.Generic.HashSet<string>(System.StringComparer.OrdinalIgnoreCase)
            { "and","the","a","an","or","but","in","on","at","to","for","of","by","as",
              "is","it","he","she","we","you","i","so","yet","nor","up","out","if","do" };

        // Extracts a speaker name from a subtitle line formatted as "Name: text...".
        // Returns null if no valid speaker prefix is found.
        private string ExtractSpeakerFromText(string text)
        {
            if (string.IsNullOrEmpty(text)) return null;
            int idx = text.IndexOf(':');
            if (idx <= 0 || idx > 30) return null;
            string candidate = text.Substring(0, idx).Trim();
            if (candidate.Length == 0 || candidate.Length > 25) return null;
            foreach (char c in candidate)
                if (char.IsDigit(c)) return null;
            if (_notAName.Contains(candidate)) return null;
            return candidate;
        }

        // Reads all four camera assignments aloud (F5 key).
        private void ReadAllCameraAssignments()
        {
            var sb = new System.Text.StringBuilder();
            bool any = false;
            for (int i = 1; i <= 4; i++)
            {
                string a = GetCameraAssignment(i);
                if (!string.IsNullOrEmpty(a) && a != "empty")
                {
                    sb.Append(T("on_camera", a, i)).Append(" ");
                    any = true;
                }
            }
            string result = any ? sb.ToString().Trim() : T("no_cam_found");
            Log("F5_CAM_READ: " + result);
            Speak(result);
        }

        // Re-reads all visible non-interactive text on the current screen.
        // Useful for catching news headlines, story text, and choice descriptions
        // that may have already been spoken (and thus skipped by the dedup filter).
        private void ReadCurrentScreenText()
        {
            var allText = new System.Collections.Generic.List<string>();

            foreach (var canvas in Resources.FindObjectsOfTypeAll<Canvas>())
            {
                if (!canvas.gameObject.activeInHierarchy) continue;
                if (canvas != canvas.rootCanvas) continue;

                foreach (var t in canvas.GetComponentsInChildren<TMP_Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (!allText.Contains(text)) allText.Add(text);
                }
                foreach (var t in canvas.GetComponentsInChildren<Text>(false))
                {
                    if (!t.gameObject.activeInHierarchy) continue;
                    if (t.GetComponentInParent<Selectable>() != null) continue;
                    string text = t.text?.Trim();
                    if (string.IsNullOrEmpty(text) || text.Length < 5) continue;
                    if (IsNumericText(text)) continue;
                    if (!allText.Contains(text)) allText.Add(text);
                }
            }

            if (allText.Count == 0) { Speak("No text found on screen."); return; }

            // Speak all found text joined together
            string combined = string.Join(". ", allText.ToArray());
            Log("F3_READ: " + combined.Substring(0, Math.Min(combined.Length, 200)));
            Speak(combined);
        }

        // ── Windows mouse click simulation ────────────────────────────────────
        // Sends a real left mouse click at the current cursor position.
        // This triggers Unity's Input.GetMouseButtonDown(0) and the built-in
        // OnMouseDown message, which is what NFB uses for room-object interaction
        // (phone, props, doors) rather than Unity's EventSystem.
        private void SimulateMouseClick()
        {
            try
            {
                mouse_event(MOUSEEVENTF_LEFTDOWN, 0, 0, 0, IntPtr.Zero);
                mouse_event(MOUSEEVENTF_LEFTUP,   0, 0, 0, IntPtr.Zero);
                Log("CLICK_MOUSE: left click simulated at current cursor position");
            }
            catch (Exception ex) { Log("CLICK_MOUSE_ERR: " + ex.Message); }
        }

        // Finds a named scene object and calls interaction methods on its non-Unity
        // MonoBehaviours.  If searchChildren=true, every child with a non-Unity script
        // is activated; otherwise just the root object itself.
        // Returns a short spoken phrase ("ahead", "to your left", etc.) describing
        // where targetPos is relative to the player's current camera direction.
        private string GetRelativeDirection(Vector3 targetPos)
        {
            if (Camera.main == null) return "nearby";
            var cam  = Camera.main.transform;
            var toTarget = targetPos - cam.position;
            toTarget.y = 0;
            var fwd   = cam.forward; fwd.y = 0; fwd.Normalize();
            var right = cam.right;   right.y = 0; right.Normalize();
            float f = Vector3.Dot(toTarget.normalized, fwd);
            float r = Vector3.Dot(toTarget.normalized, right);
            if (f >  0.7f) return "ahead of you";
            if (f < -0.7f) return "behind you";
            if (r >  0.3f) return "to your right";
            return "to your left";
        }

        // Calls a single named method (reflection) on the FIRST MonoBehaviour found that has it.
        // Stops after the first successful call — avoids the toggle-cancel problem where
        // calling multiple methods on the same object flips it on then back off.
        private void CallSingleMethod(GameObject root, string methodName)
        {
            var bf = System.Reflection.BindingFlags.Public |
                     System.Reflection.BindingFlags.NonPublic |
                     System.Reflection.BindingFlags.Instance;
            foreach (var mb in root.GetComponents<MonoBehaviour>())
            {
                if (mb == null) continue;
                var m = mb.GetType().GetMethod(methodName, bf);
                if (m != null && m.GetParameters().Length == 0)
                {
                    Log("CALL_SINGLE: " + mb.GetType().Name + "." + methodName);
                    try { m.Invoke(mb, null); }
                    catch (Exception ex) { Log("CALL_SINGLE_ERR: " + ex.Message); }
                    return;
                }
            }
            Log("CALL_SINGLE_MISS: no " + methodName + " on " + root.name);
        }

        private void ActivateSceneObject(string goName, bool searchChildren)
        {
            var bf = System.Reflection.BindingFlags.Public |
                     System.Reflection.BindingFlags.NonPublic |
                     System.Reflection.BindingFlags.Instance;
            // Methods confirmed from Assembly-CSharp.dll reflection:
            //   Telephone        → ForceClickAnswerButton()
            //   MasterTripSwitch → TripPower(), SwitchOn()
            //   ButtonAnimating  → OnControllerInputDown(), OnControllerSelect(), OnMouseDown()
            var interactMethods = new[] {
                "ForceClickAnswerButton",           // Telephone — answers the phone
                "TripPower", "SwitchOn",            // MasterTripSwitch — throws the switch
                "OnControllerInputDown",            // ButtonAnimating
                "OnControllerSelect", "OnMouseDown",// ButtonAnimating
                "Answer", "Interact", "Use", "Press", "Activate"  // generic fallbacks
            };

            var root = GameObject.Find(goName);
            if (root == null) { Log("ACTIVATE_OBJ_MISS: " + goName); return; }
            Log("ACTIVATE_OBJ: " + goName);

            var targets = searchChildren
                ? root.GetComponentsInChildren<MonoBehaviour>(true)
                : root.GetComponents<MonoBehaviour>();

            foreach (var mb in targets)
            {
                if (mb == null) continue;
                var ns = mb.GetType().Namespace ?? "";
                if (ns.StartsWith("UnityEngine") || ns.StartsWith("TMPro")) continue;
                Log("OBJ_MB: " + mb.GetType().Name + " | go=" + mb.gameObject.name);

                // Reflection call for each method.
                bool anyCallMatched = false;
                foreach (var mn in interactMethods)
                {
                    var m = mb.GetType().GetMethod(mn, bf);
                    if (m != null && m.GetParameters().Length == 0)
                    {
                        Log("OBJ_CALL: " + mb.GetType().Name + "." + mn);
                        anyCallMatched = true;
                        try { m.Invoke(mb, null); }
                        catch (Exception ex) { Log("OBJ_CALL_ERR: " + mn + " " + ex.Message); }
                    }
                }
                if (!anyCallMatched)
                    Log("OBJ_NO_MATCH: " + mb.GetType().Name + " — none of our method names found");

                // Fire every UnityEvent field (ButtonAnimating chains its next action here).
                foreach (var field in mb.GetType().GetFields(bf))
                {
                    if (!typeof(UnityEngine.Events.UnityEventBase)
                            .IsAssignableFrom(field.FieldType)) continue;
                    var ue = field.GetValue(mb) as UnityEngine.Events.UnityEvent;
                    if (ue == null) continue;
                    Log("OBJ_EVENT: " + mb.GetType().Name + "." + field.Name);
                    try { ue.Invoke(); }
                    catch (Exception ex) { Log("OBJ_EVENT_ERR: " + field.Name + " " + ex.Message); }
                }
            }
        }

        // Simulates a D-pad key tap (press + release) using the Windows API.
        // JKLI map to: J=left, K=down, L=right, I=up (matching D-pad directions).
        // nvdaController_cancelSpeech() is called immediately after the key events
        // so NVDA's own key-echo ("top","bottom","blank" etc.) is silenced.
        private void SimulateDPad(byte vk)
        {
            try
            {
                keybd_event(vk, 0, 0, IntPtr.Zero);
                keybd_event(vk, 0, KEYEVENTF_KEYUP, IntPtr.Zero);
                // Cancel whatever NVDA was about to say for the arrow key press.
                if (nvdaAvailable) nvdaController_cancelSpeech();
            }
            catch (Exception ex) { Log("DPAD_ERR: " + ex.Message); }
        }

        // ── Speak without cancelling current NVDA output ─────────────────────
        private void SpeakNoInterrupt(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Log("SPEAK_QUEUE: " + text);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (nvdaAvailable)
                        nvdaController_speakText(text); // no cancel call
                    else if (synth != null && speakMethod != null)
                        speakMethod.Invoke(synth, new object[] { text });
                }
                catch (Exception ex) { Logger.LogWarning("SpeakNoInterrupt failed: " + ex.Message); }
            });
        }

        // ── Debug logging ─────────────────────────────────────────────────────

        private void Log(string message)
        {
            if (logPath == null) return;
            try
            {
                System.IO.File.AppendAllText(logPath,
                    "[" + System.DateTime.Now.ToString("HH:mm:ss.fff") + "] " + message + "\n");
            }
            catch { }
        }

        // Returns the 5 closest ancestors as a short path, e.g. "Btn > Row > Panel > Canvas"
        private string GetShortPath(Transform t)
        {
            var parts = new string[5];
            int count = 0;
            while (t != null && count < 5) { parts[count++] = t.name; t = t.parent; }
            return string.Join(" > ", parts, 0, count);
        }

        // ── Speech ───────────────────────────────────────────────────────────

        private bool TryInitNvda()
        {
            try
            {
                int result = nvdaController_testIfRunning();
                if (result == 0) { Logger.LogInfo("NVDA detected and connected."); return true; }
                Logger.LogInfo("NVDA test returned: " + result);
                return false;
            }
            catch (Exception ex) { Logger.LogInfo("NVDA init skipped: " + ex.Message); return false; }
        }

        private void InitSapi()
        {
            try
            {
                string[] candidates = {
                    @"C:\Windows\Microsoft.NET\assembly\GAC_MSIL\System.Speech\v4.0_4.0.0.0__31bf3856ad364e35\System.Speech.dll",
                    @"C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF\System.Speech.dll",
                    @"C:\Windows\Microsoft.NET\Framework\v4.0.30319\WPF\System.Speech.dll"
                };
                string dllPath = null;
                foreach (var p in candidates) if (File.Exists(p)) { dllPath = p; break; }
                if (dllPath == null) { Logger.LogError("System.Speech.dll not found."); return; }

                var asm      = Assembly.LoadFile(dllPath);
                var type     = asm.GetType("System.Speech.Synthesis.SpeechSynthesizer");
                synth        = Activator.CreateInstance(type);
                speakMethod  = type.GetMethod("Speak", new Type[] { typeof(string) });
                speakAsyncCancelAll = type.GetMethod("SpeakAsyncCancelAll", Type.EmptyTypes);
                Logger.LogInfo("SAPI initialized.");
            }
            catch (Exception ex) { Logger.LogError("SAPI init failed: " + ex.Message); }
        }

        public void Speak(string text)
        {
            if (string.IsNullOrEmpty(text)) return;
            Log("SPEAK: " + text);
            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    if (nvdaAvailable)
                    {
                        nvdaController_cancelSpeech();
                        nvdaController_speakText(text);
                    }
                    else if (synth != null && speakMethod != null)
                    {
                        speakAsyncCancelAll?.Invoke(synth, null);
                        speakMethod.Invoke(synth, new object[] { text });
                    }
                }
                catch (Exception ex) { Logger.LogWarning("Speak failed: " + ex.Message); }
            });
        }
    }
}
