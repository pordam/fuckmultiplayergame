using System.Collections.Generic;
using Unity.Netcode;
using UnityEngine;

/// <summary>
/// GLOBAL SFX — one-shot sounds with random pitch variation so repeated
/// plays never sound identical. Drop clip arrays per event in the Inspector.
///
/// SETUP: one component on the "-- Net --" GameObject (needs its
/// NetworkObject for the relay). Call SfxManager.Play(SfxId.X) statically
/// from anywhere; PlayAt for world-positioned sounds. ClientRPC relays to
/// every machine.
///
/// SOUND BANK: the entries array is auto-populated in Awake from
/// Assets/_SFX by convention (see AutoWire) if left empty — file names map:
///   ballthrow/ballthrow2 → Throw, buttonsfx → UIClick, goal → Score,
///   catwalk → CatAlert, mouse walk/rat walk → footstep alternates.
/// </summary>
public class SfxManager : NetworkBehaviour
{
    public static SfxManager Instance { get; private set; }

    public enum SfxId { Throw, Pickup, Steal, Push, PushHit, Score, CatAlert, CatPounce, UIClick, Horn, Stun, Footstep }

    [System.Serializable]
    public class Entry
    {
        public SfxId id;
        public AudioClip[] clips;      // one or more — picks a random one per play
        [Range(0f, 1f)] public float volume = 1f;
        [Tooltip("Random pitch range around 1. 0.12 = subtle variation (recommended); 0.3+ = wild.")]
        public float pitchJitter = 0.12f;
        public bool positional;        // 3D world-positioned vs global 2D
    }

    [Header("Sound bank (auto-wired from Assets/_SFX if empty)")]
    [SerializeField] private Entry[] entries;

    [Header("Pitch")]
    [Tooltip("Global pitch multiplier. 1 = normal.")]
    [SerializeField] private float basePitch = 1f;

    private readonly Dictionary<SfxId, Entry> _bank = new();
    private AudioSource _2d;

    private void Awake()
    {
        // SINGLE-INSTANCE GUARD: the bootstrap on GameManager plus a manually
        // added component (MatchManager) can yield two managers → double
        // relays and competing banks. First one wins; later duplicates
        // self-destruct.
        if (Instance != null && Instance != this)
        {
            Destroy(this);
            return;
        }
        Instance = this;

        _2d = gameObject.AddComponent<AudioSource>();
        _2d.playOnAwake = false;
        _2d.spatialBlend = 0f;
        AutoWire();
        foreach (var e in entries)
            if (e != null && e.clips != null && e.clips.Length > 0)
                _bank[e.id] = e;

        // BANK AUDIT: say exactly what loaded, so an empty bank is visible
        // instead of silent (the "no sound" debugging session).
        var summary = new System.Text.StringBuilder();
        foreach (var e in entries)
            if (e != null)
                summary.Append($"\n  {e.id}: {(e.clips != null ? e.clips.Length : 0)} clip(s)");
        Debug.Log($"[SfxManager] bank on '{name}':{summary}", this);
    }

    /// <summary>HOST-SIDE auto-bank: MERGES defaults with whatever the user
    /// assigned in the Inspector. Previously it skipped itself whenever ANY
    /// entries existed — so a partial Inspector array (Throw + UIClick only)
    /// left Score/Pickup/CatAlert dead. Now: auto entries fill the gaps,
    /// Inspector assignments always win.</summary>
    private void AutoWire()
    {
        var defaults = new List<Entry>
        {
            new Entry { id = SfxId.Throw,      clips = LoadAll("ballthrow", "ballthrow2"), volume = 0.9f, pitchJitter = 0.15f, positional = true },
            new Entry { id = SfxId.Pickup,     clips = LoadAll("buttonsfx"), volume = 0.8f, pitchJitter = 0.2f },
            new Entry { id = SfxId.UIClick,    clips = LoadAll("buttonsfx"), volume = 0.7f, pitchJitter = 0.15f },
            new Entry { id = SfxId.Score,      clips = LoadAll("goal"),      volume = 1f,   pitchJitter = 0.1f },
            new Entry { id = SfxId.CatAlert,   clips = LoadAll("catwalk"),   volume = 0.8f, pitchJitter = 0.2f, positional = true },
            new Entry { id = SfxId.Footstep,   clips = LoadAll("mouse walk", "rat walk"), volume = 0.5f, pitchJitter = 0.25f, positional = true },
        };

        if (entries == null || entries.Length == 0)
        {
            entries = defaults.ToArray();
            return;
        }

        // Merge: Inspector entries take precedence per id; defaults fill
        // every id the user didn't define.
        var merged = new Dictionary<SfxId, Entry>();
        foreach (var e in entries)
            if (e != null && e.clips != null && e.clips.Length > 0)
                merged[e.id] = e;
        foreach (var d in defaults)
            if (!merged.ContainsKey(d.id))
                merged[d.id] = d;
        entries = new List<Entry>(merged.Values).ToArray();
    }

    private static AudioClip[] LoadAll(params string[] namePrefixes)
    {
        var found = new List<AudioClip>();
        foreach (var prefix in namePrefixes)
        {
            string p = prefix.ToLowerInvariant();

            // 1. Already-loaded clips (Editor sessions, previously played).
            foreach (var clip in Resources.FindObjectsOfTypeAll<AudioClip>())
                if (clip.name.ToLowerInvariant().StartsWith(p) && !found.Contains(clip))
                    found.Add(clip);

            if (found.Count > 0) continue;

            // 2. FORCE-LOAD from disk by known folder: Resources.FindObjectsOfT
            // ypeAll only returns clips already IN MEMORY — freshly imported
            // wavs in Assets/_SFX are lazy-loaded and invisible to it (the
            // "music plays but no SFX" bug: music loaded via its own path,
            // SFX bank was empty). AssetDatabase is editor-only, so the build
            // path relies on the clips being loaded by first use — which
            // happens because the bank caches the AudioClips directly.
#if UNITY_EDITOR
            foreach (var guid in UnityEditor.AssetDatabase.FindAssets("t:AudioClip", new[] { "Assets/_SFX" }))
            {
                var path = UnityEditor.AssetDatabase.GUIDToAssetPath(guid);
                var clip = UnityEditor.AssetDatabase.LoadAssetAtPath<AudioClip>(path);
                if (clip != null && clip.name.ToLowerInvariant().StartsWith(p) && !found.Contains(clip))
                    found.Add(clip);
            }
#endif
        }
        return found.ToArray();
    }

    /// <summary>Fire-and-forget, global (UI/world-global sounds).</summary>
    public static void Play(SfxId id) => Play(id, Vector3.zero, false);

    /// <summary>Positional: everyone hears it from the world position.</summary>
    public static void PlayAt(SfxId id, Vector3 pos) => Play(id, pos, true);

    private static void Play(SfxId id, Vector3 pos, bool positional)
    {
        if (Instance == null) return;
        Instance.PlayLocal(id, pos, positional); // caller hears immediately
        if (Instance.IsServer)
            Instance.RelayClientRpc(id, pos, positional);
    }

    [ClientRpc]
    private void RelayClientRpc(SfxId id, Vector3 pos, bool positional)
    {
        if (IsServer) return; // host already played it
        PlayLocal(id, pos, positional);
    }

    private void PlayLocal(SfxId id, Vector3 pos, bool positional)
    {
        if (!_bank.TryGetValue(id, out var e)) return;

        var clip = e.clips[Random.Range(0, e.clips.Length)];
        if (clip == null) return;

        // THE VARIATION: random pitch around base ± jitter each play.
        float pitch = basePitch * (1f + Random.Range(-e.pitchJitter, e.pitchJitter));

        if (positional)
        {
            var go = new GameObject($"sfx_{id}");
            go.transform.position = pos;
            var src = go.AddComponent<AudioSource>();
            src.spatialBlend = 1f;
            src.minDistance = 1f;
            src.maxDistance = 15f;
            src.rolloffMode = AudioRolloffMode.Linear;
            src.pitch = pitch;
            src.PlayOneShot(clip, e.volume);
            Destroy(go, clip.length / Mathf.Max(0.1f, pitch) + 0.5f);
        }
        else
        {
            _2d.pitch = pitch;
            _2d.PlayOneShot(clip, e.volume);
        }
    }

    // ---------------- GAME MUSIC ----------------
    // Separate from the SFX bank: ONE looping track, NO pitch randomization
    // (music must play exactly as authored). Auto-finds a clip named
    // "music"/"theme"/"bgm" anywhere in the project (e.g. Assets/_SFX/music.ogg),
    // or assign musicClip manually in the Inspector to override.

    private AudioSource _music;

    [Header("Music")]
    [Tooltip("Looping game music. Leave EMPTY to auto-find a clip named music/theme/bgm in the project.")]
    [SerializeField] private AudioClip musicClip;
    [Range(0f, 1f)] public float musicVolume = 0.5f;

    private void Start()
    {
        if (musicClip == null)
        {
            foreach (var name in new[] { "music", "theme", "bgm" })
            {
                musicClip = FindClipByName(name);
                if (musicClip != null) break;
            }
        }
        if (musicClip == null)
        {
            Debug.LogWarning("[SfxManager] No music clip found — drop a file named music.wav/.ogg/.mp3 (or theme/bgm) anywhere in Assets, or assign SfxManager.musicClip in the Inspector.");
            return;
        }

        _music = gameObject.AddComponent<AudioSource>();
        _music.clip = musicClip;
        _music.loop = true;          // music loops forever
        _music.playOnAwake = false;
        _music.pitch = 1f;           // NEVER randomized — music stays authentic
        _music.spatialBlend = 0f;    // global — same for every player, not positional
        _music.volume = musicVolume;
        _music.Play();
    }

    private static AudioClip FindClipByName(string namePart)
    {
        foreach (var clip in Resources.FindObjectsOfTypeAll<AudioClip>())
            if (clip.name.ToLowerInvariant().Contains(namePart))
                return clip;
        return null;
    }

    /// <summary>Volume dial for a future settings slider (0–1).</summary>
    public void SetMusicVolume(float v)
    {
        musicVolume = Mathf.Clamp01(v);
        if (_music != null) _music.volume = musicVolume;
    }
}
