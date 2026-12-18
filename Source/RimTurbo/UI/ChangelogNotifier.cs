using System;
using System.Collections.Generic;
using HarmonyLib;
using RimTurbo.Work;
using RimWorld;
using UnityEngine;
using Verse;

namespace RimTurbo.UI;

/// <summary>
/// Unobtrusive "What's new" notification: after a mod update a single letter appears in the vanilla
/// letter stack (right side of the screen) — no sound, no auto-pause, no popup. Clicking it opens
/// <see cref="Dialog_RimTurboChangelog"/>. The letter is never written to .rws saves (detached from
/// <see cref="LetterStack"/> during saving and never added to the Archive), so the mod stays save-safe.
/// Player-facing release notes live in Keyed translations: RimTurbo_Changelog_X_Y_Z. A version without
/// a Keyed entry (e.g. a pure hotfix) is silently marked as seen without posting a letter.
/// </summary>
public static class ChangelogNotifier
{
    public readonly struct Entry
    {
        public readonly string Version;
        public readonly string Date;

        public Entry(string version, string date)
        {
            Version = version;
            Date = date;
        }

        public string Key => "RimTurbo_Changelog_" + Version.Replace('.', '_');
    }

    // Newest first. Add a line here (plus RimTurbo_Changelog_X_Y_Z in both Keyed files) on every release.
    public static readonly Entry[] Entries =
    {
        new Entry("1.4.1", "2026-12-18"),
        new Entry("1.4.0", "2026-12-15"),
        new Entry("1.3.1", "2026-12-13"),
        new Entry("1.3.0", "2026-12-10"),
        new Entry("1.2.0", "2026-12-09"),
        new Entry("1.1.0", "2026-12-09"),
        new Entry("1.0.3", "2026-12-08"),
        new Entry("1.0.2", "2026-12-08"),
        new Entry("1.0.1", "2026-12-08"),
        new Entry("1.0.0", "2026-12-07"),
    };

    public const int MaxVersionsInLetter = 6;
    public const string FullChangelogUrl = "https://steamcommunity.com/sharedfiles/filedetails/changelog/3852321284";

    private static readonly List<KeyValuePair<int, Letter>> _detachedForSave = new List<KeyValuePair<int, Letter>>();
    private static bool _installed;

    public static void Install(Harmony harmony)
    {
        if (_installed) return;
        _installed = true;
        harmony.Patch(
            AccessTools.Method(typeof(Game), nameof(Game.FinalizeInit)),
            postfix: new HarmonyMethod(typeof(ChangelogNotifier), nameof(GameFinalizeInitPostfix)));
        harmony.Patch(
            AccessTools.Method(typeof(LetterStack), nameof(LetterStack.ExposeData)),
            prefix: new HarmonyMethod(typeof(ChangelogNotifier), nameof(LetterStackExposeDataPrefix)) { priority = Priority.First },
            finalizer: new HarmonyMethod(typeof(ChangelogNotifier), nameof(LetterStackExposeDataFinalizer)));
        var mapFillComps = AccessTools.Method(typeof(Map), "FillComponents");
        if (mapFillComps != null)
        {
            harmony.Patch(
                mapFillComps,
                postfix: new HarmonyMethod(typeof(ChangelogNotifier), nameof(MapFillComponentsPostfix)));
        }
    }

    public static string CurrentVersion
    {
        get
        {
            string v = RimTurboMod.ContentPack?.ModMetaData?.ModVersion;
            return string.IsNullOrWhiteSpace(v) ? Entries[0].Version : v.Trim();
        }
    }

    // ---------------- Text helpers ----------------

    /// <summary>Active language → English Keyed → null (so other languages fall back to English notes).</summary>
    public static string TryGetText(string key)
    {
        if (key.CanTranslate()) return key.Translate().Resolve();
        LoadedLanguage def = LanguageDatabase.defaultLanguage;
        if (def != null && def.TryGetTextFromKey(key, out TaggedString t) && !t.RawText.NullOrEmpty())
        {
            return t.Resolve();
        }
        return null;
    }

    public static bool HasNotes(Entry e) => !TryGetText(e.Key).NullOrEmpty();

    public static string TrOrEnglish(string key, string fallback) => TryGetText(key) ?? fallback;

    // ---------------- Version logic ----------------

    private static Version ParseVersion(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        return Version.TryParse(s.Trim(), out Version v) ? v : null;
    }

    /// <summary>
    /// Versions (newest first) to show after updating from <paramref name="lastSeen"/> to <paramref name="current"/>.
    /// Empty lastSeen (fresh install or first version with this feature) → welcome + only the current version's notes.
    /// </summary>
    public static List<Entry> ComputePending(string lastSeen, string current, out bool welcome)
    {
        var result = new List<Entry>();
        welcome = string.IsNullOrWhiteSpace(lastSeen);
        Version cur = ParseVersion(current);

        if (welcome)
        {
            foreach (Entry e in Entries)
            {
                Version ev = ParseVersion(e.Version);
                bool same = cur != null && ev != null ? ev == cur : e.Version == current;
                if (same && HasNotes(e))
                {
                    result.Add(e);
                    break;
                }
            }
            return result;
        }

        Version seen = ParseVersion(lastSeen);
        if (cur == null || seen == null)
        {
            // Unparseable versions: only act on a plain string change, show the exact current entry.
            if (lastSeen.Trim() == current) return result;
            foreach (Entry e in Entries)
            {
                if (e.Version == current && HasNotes(e)) result.Add(e);
            }
            return result;
        }

        if (seen >= cur) return result;
        foreach (Entry e in Entries)
        {
            Version ev = ParseVersion(e.Version);
            if (ev == null || ev <= seen || ev > cur || !HasNotes(e)) continue;
            result.Add(e);
            if (result.Count >= MaxVersionsInLetter) break;
        }
        return result;
    }

    // ---------------- Persisted "seen" state (mod settings file, never .rws) ----------------

    public static void MarkSeen(bool persist = true)
    {
        RimTurboSettings s = RimTurboMod.Settings;
        if (s == null) return;
        string cur = CurrentVersion;
        if (s.lastSeenChangelogVersion == cur) return;
        s.lastSeenChangelogVersion = cur;
        if (persist)
        {
            try
            {
                s.Write();
            }
            catch (Exception ex)
            {
                Log.Warning($"[RimTurbo 1.7] Could not persist changelog state: {ex.Message}");
            }
        }
    }

    // ---------------- Letter posting ----------------

    public static void GameFinalizeInitPostfix()
    {
        if (RimTurboMod.BenchMode != null) return;
        LongEventHandler.ExecuteWhenFinished(TryPostLetter);
    }

    public static void TryPostLetter()
    {
        try
        {
            if (RimTurboMod.BenchMode != null) return;
            RimTurboSettings s = RimTurboMod.Settings;
            if (s == null || Current.ProgramState != ProgramState.Playing || Find.LetterStack == null) return;

            string cur = CurrentVersion;
            if (s.lastSeenChangelogVersion == cur) return;

            List<Entry> pending = ComputePending(s.lastSeenChangelogVersion, cur, out bool welcome);
            if (!s.showChangelogLetter || pending.Count == 0)
            {
                MarkSeen();
                return;
            }
            if (PostLetterNow(pending, welcome) != null)
            {
                MarkSeen();
            }
        }
        catch (Exception ex)
        {
            Log.Warning($"[RimTurbo 1.7] Changelog letter skipped: {ex}");
        }
    }

    public static ChangelogLetter FindActiveLetter()
    {
        List<Letter> letters = Find.LetterStack?.LettersListForReading;
        if (letters == null) return null;
        for (int i = 0; i < letters.Count; i++)
        {
            if (letters[i] is ChangelogLetter cl) return cl;
        }
        return null;
    }

    /// <summary>Adds the letter directly to the stack: no sound, no pause, no Archive entry, no UniqueID consumption.</summary>
    public static ChangelogLetter PostLetterNow(List<Entry> versions, bool welcome, bool persistOnSeen = true)
    {
        if (Find.LetterStack == null || versions == null || versions.Count == 0) return null;
        ChangelogLetter existing = FindActiveLetter();
        if (existing != null) return existing;

        LetterDef def = DefDatabase<LetterDef>.GetNamedSilentFail("RimTurbo_ChangelogLetter") ?? LetterDefOf.PositiveEvent;
        var letter = new ChangelogLetter
        {
            ID = ChangelogLetter.FixedLetterId,
            def = def,
            lookTargets = new LookTargets(),
            arrivalTime = Time.time,
            arrivalTick = Find.TickManager?.TicksGame ?? 0,
            Versions = versions,
            Welcome = welcome,
            PersistOnSeen = persistOnSeen,
        };
        letter.Label = WorkAutoAssigner.TrFmt("RimTurbo_Changelog_LetterLabel", "RimTurbo {0}: what's new", versions[0].Version);
        Find.LetterStack.LettersListForReading.Add(letter);
        return letter;
    }

    // ---------------- Save exclusion ----------------

    public static void LetterStackExposeDataPrefix(LetterStack __instance)
    {
        if (Scribe.mode != LoadSaveMode.Saving || __instance == null) return;
        _detachedForSave.Clear();
        List<Letter> letters = __instance.LettersListForReading;
        if (letters == null) return;
        for (int i = letters.Count - 1; i >= 0; i--)
        {
            if (letters[i] is ChangelogLetter)
            {
                _detachedForSave.Add(new KeyValuePair<int, Letter>(i, letters[i]));
                letters.RemoveAt(i);
            }
        }
    }

    public static Exception LetterStackExposeDataFinalizer(LetterStack __instance, Exception __exception)
    {
        if (_detachedForSave.Count > 0)
        {
            List<Letter> letters = __instance?.LettersListForReading;
            if (letters != null)
            {
                // Removed in descending index order → re-insert in ascending order.
                for (int i = _detachedForSave.Count - 1; i >= 0; i--)
                {
                    KeyValuePair<int, Letter> kv = _detachedForSave[i];
                    if (!letters.Contains(kv.Value))
                    {
                        letters.Insert(Mathf.Clamp(kv.Key, 0, letters.Count), kv.Value);
                    }
                }
            }
            _detachedForSave.Clear();
        }
        return __exception;
    }

    /// <summary>
    /// Automatically purges any legacy v1.3.x ProbeMapComponent42 deserialized from older saves so the next
    /// save/autosave writes a 100% pure vanilla .rws with zero RimTurbo classes.
    /// </summary>
    public static void MapFillComponentsPostfix(Map __instance)
    {
        List<MapComponent> comps = __instance?.components;
        if (comps == null) return;
        for (int i = comps.Count - 1; i >= 0; i--)
        {
            if (comps[i] is Benchmarks.BenchmarkRunner.ProbeMapComponent42)
            {
                comps.RemoveAt(i);
            }
        }
    }
}

public class ChangelogLetter : Letter
{
    public const int FixedLetterId = -73450001;

    public List<ChangelogNotifier.Entry> Versions = new List<ChangelogNotifier.Entry>();
    public bool Welcome;
    public bool PersistOnSeen = true;

    public override bool CanShowInLetterStack => true;

    public override bool CanDismissWithRightClick => true;

    protected override string GetMouseoverText()
    {
        string ver = Versions.Count > 0 ? Versions[0].Version : ChangelogNotifier.CurrentVersion;
        return WorkAutoAssigner.TrFmt(
            "RimTurbo_Changelog_LetterTip",
            "Short list of changes in RimTurbo {0}.\n\nLeft-click to open, right-click to dismiss.",
            ver);
    }

    public override void OpenLetter()
    {
        List<ChangelogNotifier.Entry> versions = Versions;
        bool welcome = Welcome;
        if (Find.LetterStack != null && Find.LetterStack.LettersListForReading.Contains(this))
        {
            Find.LetterStack.RemoveLetter(this); // → Removed() → MarkSeen
        }
        else
        {
            ChangelogNotifier.MarkSeen(PersistOnSeen);
        }
        Find.WindowStack.Add(new Dialog_RimTurboChangelog(versions, welcome));
    }

    public override void Removed()
    {
        ChangelogNotifier.MarkSeen(PersistOnSeen);
    }
}

public class Dialog_RimTurboChangelog : Window
{
    private readonly HashSet<string> _newVersions = new HashSet<string>();
    private readonly bool _welcome;
    private bool _showAll;
    private Vector2 _scroll;

    public override Vector2 InitialSize => new Vector2(640f, 600f);

    public Dialog_RimTurboChangelog(List<ChangelogNotifier.Entry> newVersions, bool welcome)
    {
        if (newVersions != null)
        {
            foreach (ChangelogNotifier.Entry e in newVersions) _newVersions.Add(e.Version);
        }
        _welcome = welcome;
        _showAll = _newVersions.Count == 0;
        doCloseX = true;
        doCloseButton = false;
        closeOnClickedOutside = true;
        absorbInputAroundWindow = false;
        forcePause = false;
        preventCameraMotion = false;
        draggable = true;
        onlyOneOfTypeAllowed = true;
    }

    private List<ChangelogNotifier.Entry> VisibleEntries()
    {
        var list = new List<ChangelogNotifier.Entry>();
        foreach (ChangelogNotifier.Entry e in ChangelogNotifier.Entries)
        {
            if (!ChangelogNotifier.HasNotes(e)) continue;
            if (_showAll || _newVersions.Contains(e.Version)) list.Add(e);
        }
        return list;
    }

    public override void DoWindowContents(Rect inRect)
    {
        const float buttonsH = 36f;
        float y = inRect.y;

        Text.Font = GameFont.Medium;
        string title = WorkAutoAssigner.Tr("RimTurbo_Changelog_Title", "RimTurbo — what's new");
        float titleH = Text.CalcHeight(title, inRect.width - 30f);
        Widgets.Label(new Rect(inRect.x, y, inRect.width - 30f, titleH), title);
        y += titleH + 6f;
        Text.Font = GameFont.Small;

        if (_welcome)
        {
            string welcome = ChangelogNotifier.TrOrEnglish(
                "RimTurbo_Changelog_Welcome",
                "From now on, a short list of changes will appear here in the letter stack after each RimTurbo update. You can turn this off in Options → Mod Settings → RimTurbo 1.7.");
            GUI.color = new Color(0.8f, 0.8f, 0.8f);
            float wh = Text.CalcHeight(welcome, inRect.width);
            Widgets.Label(new Rect(inRect.x, y, inRect.width, wh), welcome);
            GUI.color = Color.white;
            y += wh + 8f;
        }

        Widgets.DrawLineHorizontal(inRect.x, y, inRect.width);
        y += 6f;

        Rect outRect = new Rect(inRect.x, y, inRect.width, inRect.yMax - y - buttonsH - 10f);
        List<ChangelogNotifier.Entry> entries = VisibleEntries();
        float viewW = outRect.width - 16f;

        float totalH = 0f;
        foreach (ChangelogNotifier.Entry e in entries)
        {
            totalH += 30f + Text.CalcHeight(ChangelogNotifier.TryGetText(e.Key), viewW - 12f) + 14f;
        }

        Rect viewRect = new Rect(0f, 0f, viewW, Mathf.Max(totalH, outRect.height - 1f));
        Widgets.BeginScrollView(outRect, ref _scroll, viewRect);
        float cy = 0f;
        foreach (ChangelogNotifier.Entry e in entries)
        {
            Text.Font = GameFont.Medium;
            string header = WorkAutoAssigner.TrFmt("RimTurbo_Changelog_VersionHeader", "Version {0} — {1}", e.Version, e.Date);
            float hw = Text.CalcSize(header).x;
            Widgets.Label(new Rect(0f, cy, viewW, 30f), header);
            Text.Font = GameFont.Small;
            if (_newVersions.Contains(e.Version))
            {
                string tag = WorkAutoAssigner.Tr("RimTurbo_Changelog_NewTag", "NEW");
                Vector2 ts = Text.CalcSize(tag);
                Rect tagRect = new Rect(hw + 10f, cy + 6f, ts.x + 10f, 20f);
                Widgets.DrawBoxSolid(tagRect, new Color(0.94f, 0.71f, 0.16f, 0.85f));
                GUI.color = Color.black;
                Text.Anchor = TextAnchor.MiddleCenter;
                Widgets.Label(tagRect, tag);
                Text.Anchor = TextAnchor.UpperLeft;
                GUI.color = Color.white;
            }
            cy += 30f;

            string body = ChangelogNotifier.TryGetText(e.Key);
            float bh = Text.CalcHeight(body, viewW - 12f);
            Widgets.Label(new Rect(12f, cy, viewW - 12f, bh), body);
            cy += bh + 14f;
        }
        Widgets.EndScrollView();

        // Buttons
        float bw = (inRect.width - 30f) / 4f;
        float by = inRect.yMax - buttonsH;
        bool hasOlder = false;
        foreach (ChangelogNotifier.Entry e in ChangelogNotifier.Entries)
        {
            if (!_newVersions.Contains(e.Version) && ChangelogNotifier.HasNotes(e))
            {
                hasOlder = true;
                break;
            }
        }
        if (hasOlder && _newVersions.Count > 0)
        {
            string toggle = _showAll
                ? WorkAutoAssigner.Tr("RimTurbo_Changelog_ShowNew", "Only new")
                : WorkAutoAssigner.Tr("RimTurbo_Changelog_ShowAll", "Full history");
            if (Widgets.ButtonText(new Rect(inRect.x, by, bw, buttonsH), toggle))
            {
                _showAll = !_showAll;
                _scroll = Vector2.zero;
            }
        }
        if (Widgets.ButtonText(new Rect(inRect.x + (bw + 10f), by, bw, buttonsH), WorkAutoAssigner.Tr("RimTurbo_Changelog_OpenSettings", "Mod settings")))
        {
            Mod mod = LoadedModManager.GetMod<RimTurboMod>();
            Close();
            if (mod != null) Find.WindowStack.Add(new Dialog_ModSettings(mod));
        }
        if (Widgets.ButtonText(new Rect(inRect.x + (bw + 10f) * 2f, by, bw, buttonsH), WorkAutoAssigner.Tr("RimTurbo_Changelog_FullLog", "Details (Workshop)")))
        {
            Application.OpenURL(ChangelogNotifier.FullChangelogUrl);
        }
        if (Widgets.ButtonText(new Rect(inRect.x + (bw + 10f) * 3f, by, bw, buttonsH), "CloseButton".Translate()))
        {
            Close();
        }
    }
}
