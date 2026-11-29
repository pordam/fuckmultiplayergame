
## 1. UI Toolkit: a full-screen overlay left enabled eats ALL input

**The bug.** After a match ended and the lobby re-appeared, lobby buttons
rendered fine but never responded to clicks — on both host and client.
Fresh editor sessions always worked.

**The root cause.** The project has three UIDocuments (lobby, pause menu,
match HUD) sharing **one Panel Settings asset = one runtime panel**. The
match HUD's root element (`hud-root`) is **full-screen** with default
`pickingMode = Position`. It was enabled when the match started (to show
clock/scores) and **never disabled when the match ended**. UI Toolkit input
picks the topmost pickable element under the cursor — so every click landed
on the invisible full-screen HUD wall, and the lobby beneath received
nothing.

**Why it took so long to find:**
- The overlay is *invisible* — it only draws small corner labels; 95% is
  transparent pickable space
- It's *state-dependent* — exists only after a match, so fresh sessions
  always worked
- Every fix attempt operated on the lobby document (the layer *underneath*)
- The Event Debugger initially seemed to show "no panel", which misled us;
  panels are listed by PanelSettings, and with a shared panel the naming is
  ambiguous — weak signal, don't over-trust it

**The decisive diagnostic.** A panel-level probe comparing what the *panel*
receives vs what the *lobby root* receives:

```csharp
panel.visualTree.RegisterCallback<PointerDownEvent>(e =>
    Debug.Log($"[Probe] PANEL DOWN target={(e.target as VisualElement)?.name}"),
    TrickleDown.TrickleDown);
```

`PANEL DOWN target=hud-root` while the lobby-root probe stayed silent =
something else wins the pick. The target name *is* the culprit.

**The fix.** Every "show overlay" must have a paired "hide overlay":
- Match start: HUD enabled; lobby hidden
- Lobby return: HUD document disabled **and** its root set
  `display: None` + `pickingMode: Ignore` (belt-and-braces)
- Pause menu: same treatment whenever closed

**General rule:** a full-screen UI Toolkit element left enabled after its
feature ends is an invisible input wall. It doesn't need to be visible to
block — just enabled and pickable. When adding any overlay UI, give it a
show/hide pair and default its root to `pickingMode: Ignore` when hidden.

**Sub-lesson:** the first version of the fix compared
`rootVisualElement.name == "hud-root"` — but `hud-root` is a child *inside*
the UXML; the UIDocument's auto-generated `rootVisualElement` has no name.
Query descendants with `root.Q("hud-root")` instead.

**Gotchas hit while diagnosing (don't repeat):**
- Cycling the EventSystem (disable→enable) **breaks InputSystemUIInputModule
  device registration** — after it, no pointer events reach *any* UI, even at
  session start. Removed entirely; never do this as a "reset".
- Toggling the lobby GameObject / UIDocument component / display style, and
  rebinding, all failed identically — because the overlay was above them.
  When one layer's fixes all fail identically, suspect a layer above.
- `rootVisualElement` returning non-null 0 frames after re-activation is NOT
  proof of a fresh tree — UIDocument retains the root container. Wait for
  children to be queryable (`root.Q<Button>("start-btn") != null`).

**Working pattern (current):** lobby GameObject stays active forever; its
UIDocument component is toggled to rebuild the tree on each show; coroutine
yields one frame, waits for a tree whose buttons are queryable, binds once
per tree (tracked by `_boundRoot`), re-applies remembered panel state.
EventSystem is never touched. ENTER key starts the match as a UI-independent
fallback.

---

# Lessons Learned — Rat Rumble Multiplayer Project

A running record of bugs hit, root causes found, and patterns established
while building the multiplayer party game (NGO + UI Toolkit + Cinemachine 2
+ Input System on Unity 6000.3.5f2). Read this before touching networking,
UI, or physics at rat scale.

---

## 2. Match flow: return to lobby

**Architecture decision:** after testing both, the SOFT RESET wins. A
networked scene reload (`NetworkManager.SceneManager.LoadScene`) works solo
but freezes with >1 client (NGO scene-sync handshake + despawn/respawn
races + Vivox channel re-join conflicts). The soft flip failed originally
only due to separate bugs, each since fixed:

| Original failure | Fix |
|---|---|
| Dead lobby buttons | HUD overlay fix (section 1) |
| HUD raycast eating clicks | `raycastTarget = false` on all HUD uGUI Graphics |
| Locked cursor on return | explicit unlock in `OnGameReturned` |
| Players moving in lobby | phase gate in `PlayerMovementAdvanced.Update` |
| Double-fired handlers | bind guard tracking the bound root |
| World not resetting | stamp wipe + food despawn + cat home teleport |
| Stale player position authority | teleport via targeted ClientRpc on the OWNER's machine |

**Rules learned:**
- Player transforms are **client-authoritative** — the server writing to a
  puppet is overwritten by the owner's broadcasts (kinematic-body warnings +
  position tug-of-war + client freeze). Any repositioning runs on the owner
  via targeted ClientRpc.
- Make state transitions **idempotent** — the Lobby flip was observed
  multiple times; each extra pass re-teleported everyone.
- Role-correct UI on return: host gets Hosting panel, clients get Client
  panel (Leave/Quit).
- Vivox channel re-join after scene reload throws
  `InvalidOperationException: already an active channel` — another reason
  the soft reset won.

**MatchManager reset (OnGameReturnedReset, server, idempotent):** Phase →
Waiting, scores 0, stamps → -1, despawn spawner-produced food, cat →
`ServerResetToHome()`, players → targeted teleport RPC to spawn points
(+0.3m drop-in, velocity zeroed).

---

## 3. Spawning: the fall-through problem

**Symptom.** P2 (or post-reload players) falls through the floor at spawn —
intermittently.

**Causes found:** exact-height spawn positions embed the capsule in floor
geometry at rat scale (0.09m player!); client-auth NetworkTransform commit
races overwrite the server's spawn position.

**Fixes (both in place):**
1. **Drop-in spawn** — spawn 0.3m above the point; gravity does the rest;
   embedding becomes impossible
2. **Respawn watchdog** — server watches each fresh spawn for 6s; if the
   player sinks >1m below the safe height, teleport back up (self-healing
   for every variant of the race)

**Scene-reload respawn:** `OnClientConnected` never fires for
already-connected clients — after any scene reload, the spawn manager must
scan `ConnectedClientsList` and spawn missing PlayerObjects (deterministic
slot order = sorted ClientId).

**Callback registration after scene reload:** the NetworkManager persists
across scene loads; re-registered delegates double-fire.
`ConnectionApprovalCallback` is a *property with a throwing setter*, not a
C# event — guard with `if (callback == null)` before assigning. Real events
get `-=` then `+=`.

---

## 4. Rat-scale physics gotchas

**Ground check margins.** A ray exactly as long as the floor distance has
ZERO margin — a tilted capsule on a 39° slope sits 4mm lower and the ray
misses → permanently airborne on slopes (no drive, no jump). Current ray:
`playerHeight * 0.5f + playerHeight * 1.0f` (feet + 100% margin). Generous
but safe; jump hangover is 2 frames and imperceptible.

**Ground check shape.** A thin center ray falls into seams between floor
pieces → grounded flickers → wedged. Use a **SphereCast** (0.02 radius) —
bridges gaps smaller than its radius.

**Step assist.** Rigidbody+capsule has no CharacterController step offset.
Step-assist probes (forward cast at ledge-top height, down cast above the
obstacle, `stepHeight` validation) auto-climb small ledges. Note: it can't
help in *tunnels* (chair frames) — concave furniture needs simple box hull
colliders, not mesh colliders.

**Slopes need all of:** layer on `whatIsGround` (1537 = bits 0/9/10), a
collider, angle < `maxSlopeAngle` (50), and (for the cat) Navigation Static
+ layer 10 for the NavMesh bake. The NavMeshSurface only collects layer 10
(`m_LayerMask: 1024`) — furniture on any other layer is invisible to the
bake and the cat walks through it.

**Tunneling.** Small fast bodies (food at ~18 m/s charge-throw, 36cm/tick
at 0.02s steps) leap past thin geometry. Fix: Rigidbody **Collision
Detection = Continuous Dynamic**, enforced in `FoodItem.Awake`.

**Slope sticky force scaling.** The tutorial's hard-coded slope-stick force
(80f) was tuned for human scale — at rat scale it exceeded the entire
uphill drive (24N). Scale forces with `moveSpeed`, never hard-code.

---

## 5. NGO (Netcode) patterns that keep biting

**NetworkBehaviour index desync.** NGO syncs NetworkBehaviours by component
ORDER on the GameObject. Adding/removing/reordering any NetworkBehaviour
(NetworkTransform included) on a scene NetworkObject requires **saving the
scene AND restarting every other instance** before testing. Content changes
sync live; structure changes don't.

**Nested NetworkObjects.** Only scene objects support nested NetworkObjects.
Player prefab children must never carry one (the "add NetworkObject?" dialog
on a child = always No).

**One ConnectionApprovalCallback.** Property with a throwing setter, not a
C# event — guard `if (callback == null)` before assigning on scene reloads.

**Scene reload + multiplayer = fragile.** Scene-sync handshake, player
respawn races, Vivox re-join conflicts. Prefer in-place state resets.

**Ownership before authority.** Pickup/throw/steal/fling all follow the same
pattern: server validates + clears/sets server-owned NetworkVariables, then
a targeted ClientRpc applies physics **on the owning machine** (owner-sim
transforms). Server-side writes to client-owned transforms are fights you
lose.

**Targeted ClientRpc for per-player effects** (fling, stun, teleport):

```csharp
var rpcParams = new ClientRpcParams { Send = new ClientRpcSendParams
    { TargetClientIds = new[] { clientId } } };
SomeClientRpc(args, rpcParams);
```

Inside the RPC, resolve the player via `LocalClient.PlayerObject`, NEVER
`GetComponent` — the RPC executes on the cat/script's object, not the
player's.

**Steal lockouts.** Per-pair `(locked, target)` dictionary stored STATIC on
the server (steal RPCs execute on the host's copy of the *stealer's* object;
per-instance dicts never see pairs recorded by other players). Store key =
`(victim, thief)`; lookup key = `(stealer, victim)` — opposite orders, the
asymmetry is the point.

**Server components (GoalZone, CatAI, FoodItem) validate everything
server-side**: holder actually matches, food actually stored, lockout
actually expired. Client requests are suggestions; the server is the
referee.

---

## 6. Camera (Cinemachine 2, bundled)

- The project bundles **Cinemachine 2** (`Assets/Cinemachine`, namespace
  `Cinemachine`) — NOT the package `Unity.Cinemachine`. Wrong using = CS0234.
- **Camera.fieldOfView is stomped by Cinemachine every frame.** Zoom by
  writing the FreeLook's **top-level shared lens** (`freeLook.m_Lens`),
  which CommonLens propagates to all rigs. Write **every frame while
  zoomed** (a change-detector gate stops writing at charge=1.0 and the lens
  snaps back).
- The lobby camera is a **dedicated plain Camera** — lobby visual/projection
  state is never touched by gameplay (Cinemachine blends, FOV zoom). Swap
  driven by match phase.
- **Wall clipping:** Cinemachine Collider extension on the FreeLook (Camera
  Radius ~0.05, Pull Camera Forward) + camera **Near Clip 0.01** (default
  0.3 is human-scale; at rat scale everything flickers).
- Model facing: animation-driven roots overwrite manual rotations — wrap
  the model in an empty parent (`ModelHolder`, Y=180) and put the Animator
  **on the object above the Armature** (bones are driven; the
  SkinnedMeshRenderer child just follows).
- Avatar binds by transform path relative to the Animator. Animator must
  sit where the Armature is a direct child (ModelHolder), Avatar asset
  assigned, **Apply Root Motion OFF** (NavMeshAgent owns movement).
- NavMesh agents teleport with `agent.Warp()`, never `transform.position`.

---

## 7. Multiplayer per-player state patterns

- **Colors:** server assigns unique index per spawn slot (no two players
  same color); apply to ALL body renderers (`GetComponentsInChildren`,
  skip FX-named children like Glasses/Outline/LandingMarker). A single
  `_headRenderer` pointing at a hidden helper sphere = "everyone is blue"
  forever, with perfect logs.
- **Cat:** server-authoritative AI, NetworkTransform for visibility,
  phase-gated (frozen until GameManager says Playing), NetworkVariable<bool>
  for walk animation sync (no NetworkAnimator needed).
- **Spawner:** host-authoritative, phase-gated, `maxAlive` cap, prefab
  array with random pick + Y rotation, spawn at transform + lift so items
  drop INTO the bowl.
- **GoalZone:** trigger volume on the goal ROOT with a supported collider
  type (Box/Sphere/Capsule/convex Mesh — `Collider.ClosestPoint` lies on
  concave meshes and always returns "inside"!). Food stamped `StoredByTeam`
  when inside AND slow (<1 m/s) — instant stamp, no rest confirmation
  (latency > purity). HUD counts stamps live; the horn freezes the tally.
- **Steal:** E on a nearby holder (2.5m, no LOS for floor food; LOS required
  for goal-stored food so you must reach INTO the trashcan). Instant server
  claim handoff. 3s victim→thief lockout.

---

## 8. Debugging methodology (what actually worked)

1. **Instrument the layer you suspect, then let the log pick the layer.**
   The panel-level probe (`PANEL DOWN target=hud-root`) ended days of
   guessing in one line.
2. **Log with object context** (`Debug.Log(msg, this)`) so console entries
   click-jump to the source.
3. **Write-on-change for HUD/TMP text** — per-frame SetText churns the font
   pipeline (FontEngine hit 2.4GB in a shutdown report).
4. **Console flooding freezes the editor.** Per-frame telemetry during a
   match is thousands of stack-traced entries. Strip diagnostics once the
   bug is fixed — wrap them in `#if UNITY_EDITOR` while they live.
5. **"Reboot fixed it" means accumulated session state** — two parallel
   editor instances + dozens of play cycles leak driver/memory state.
   Restart editors between long sessions; if a freeze recurs in a FRESH
   session, only then suspect code.
6. **Physics telemetry reading order:** contacts (ground truth) vs raycast
   (the game's opinion) — when they disagree, the ray is lying (wrong
   layer, wrong length, wrong origin).
7. **When fixes on one layer all fail identically, suspect a layer ABOVE.**
   Eight lobby fixes failed because a HUD overlay sat over all of them.
8. **The Event Debugger lists panels by PanelSettings** — with a shared
   panel, "my document isn't listed" is weak evidence. Prefer probes.

---

## Current architecture snapshot

- **GameManager** — Lobby/Playing NetworkVariable; `StartGameRpc` (host);
  `OnGameStarted`/`OnGameReturned` static events
- **MatchManager** — Phase/TimeLeft/ScoreA/ScoreB/WinnerTeam
  NetworkVariables; stamp tally; horn → banner (5s) → soft reset
- **LobbyController/LobbyUI** — hosting flow (local host ↔ Relay), UI
  visibility via UIDocument toggle, ENTER-key fallback for Start
- **PlayerSpawnManager** — connection approval, slot spawning, drop-in +
  watchdog, reload-respawn
- **PlayerColour** — unique slot colors applied body-wide
- **CatAI** — server-auth roam/chase/catch NavMesh AI, fling+stun via
  targeted RPC, phase gate, home reset
- **FoodSpawner / FoodItem / GoalZone / PlayerThrowing** — spawn cycle,
  CCD, owner-stamp storage, instant steal with per-pair lockout
- **SceneCameraBinder** — re-points scene camera rig at spawned clones,
  ownership healing for spawn races
- **LobbyCameraSwitch** — dedicated lobby camera vs gameplay rig swap
- **Remaining cleanup TODO:** strip debug probes (LobbyUI PointerDown/UP/
  CLICK + input-chain line, MatchHUD reset-trace, duplicate-detective,
  START-click logs) for the release build

---

## CRITICAL RULES — how this file got a whole new chapter

### Never edit source files with PowerShell string surgery

**What happened.** An edit inserted a small method into
`PlayerMovementAdvanced.cs` (33KB, ~800 lines — the most important script in
the project) via a raw `$raw.Insert(...) | Set-Content` one-liner. A careless
`| Out-Null` on the pipeline reassigned the content variable to nothing, and
`Set-Content` dutifully wrote an **empty file**. The script was 3 bytes (just
a UTF-8 BOM). Everything in it was gone from disk.

**Why backups didn't exist:** no VS backup folder, no VS Code history, no
shadow copies (needs admin), and the `Ignore/` folder held only a pre-netcode
tutorial version. The file existed only in `Library/ScriptAssemblies/
Assembly-CSharp.dll` — Unity's compiled output.

**How it was recovered** (kept for next time):
1. `ilspycmd` from NuGet (`api.nuget.org/v3-flatcontainer/ilspycmd/9.1.0.7988/
   ilspycmd.9.1.0.7988.nupkg`), run on the installed .NET 10 with
   `"rollForward": "LatestMajor"` in its runtimeconfig (tool targets net8).
2. `ilspycmd -t PlayerMovementAdvanced Assembly-CSharp.dll` → decompiled C#.
3. Fixed ILSpy C#-9-vs-IL artifacts: `((Vector3)(ref v)).member` → `v.member`;
   `((T)(ref v))..ctor(args)` → `v = new T(args)`; `LayerMask.op_Implicit(x)`
   → `x`; `ref` → `out` on Raycast/SphereCast hit params; delete the
   `__getTypeName` / `__initializeVariables` / `__initializeRpcs` overrides
   (they're NGO codegen-only, not real source); missing
   `QueryTriggerInteraction` arg where op_Implicit collapsed one.
4. Re-applied the lost new edits on top, compile-check.

**The rules, so this never happens again:**
- **Always use the edit tool for source changes.** It validates `old_text`
  and writes atomically. PowerShell writes are for *generated files* only.
- **Never pipe a variable into `Out-Null` on an assignment line** —
  `$x = $x.Replace(...) | Out-Null` destroys `$x`.
- **Before any multi-line scripted edit, copy the target to a `.bak` first.**
  One second of copying beats an hour of decompiling.
- **A compile check after every edit is non-negotiable** — truncation would
  have been caught one edit earlier otherwise.
- If a file is ever lost again: check `Library/ScriptAssemblies/*.dll` and
  decompile (`ilspycmd -t TypeName`) — the last successful compile is a full
  backup of every script.

### One transform, one rotation owner

`ThirdPersonCam` (legacy player-rotation slerp) and
`PlayerMovementAdvanced.UpdateModelFacing` (yaw-offset model turn) both
rotated the rat's model — the two writers fought, the yaw offset never stuck,
and rotation jittered. The camera script owns `orientation` (movement basis)
ONLY; the model child's rotation belongs to the movement script alone. When
adding a feature that writes to a transform's rotation, grep first for other
writers.

### Client-auth transforms: the OWNER must fix itself

With `ClientNetworkTransform`, the owning client's position commits beat any
server-side teleport (the spawn watchdog's fixes were being overwritten —
"player falls through the map, sometimes recovers"). Fall-through recovery
(`VoidSafetyNet`), spawn-position pre-seeding before `SpawnAsPlayerObject`,
and any position authority fix must run on the owner. Also: a prefab's baked
root position is committed by the owner in the spawn race — keep prefab roots
at (0,0,0) before saving.

### Additive impulses + SpeedControl clamp = dead dash

The movement script clamps velocity to `moveSpeed` (~1 m/s at rat scale)
every frame. Any dash implemented as `AddForce(impulse)` dies the frame after
it starts on the ground (drag + clamp) but flies in the air (no drag) — the
"ground push is tiny, jump push is huge" bug. Dashes must: (1) SET velocity
to a fixed speed (ground/air parity), and (2) open a timed dash window
(`OpenDashWindow`) during which SpeedControl and drag stand aside.

### Vivox: serialize leave-before-join, and check ActiveChannels first

Player respawns (team switch/shuffle) despawn the old object (async
`LeaveAllChannelsAsync` in flight) and immediately join from the new one —
Vivox throws "already an active channel". Check
`ActiveChannels.ContainsKey(channel)` and adopt; leave explicitly before
joining; never issue a redundant join (the SDK logs its own exception even
when the call resolves).

### NetworkBehaviour.IsServer silently false without a NetworkObject

A `NetworkBehaviour` on a GameObject with **no NetworkObject** compiles fine
but `IsServer`/`IsOwner` are permanently false — all gated code silently
never runs (the FoodSpawnCoordinator spawned nothing). For host-only logic on
plain scene objects, use `MonoBehaviour` +
`NetworkManager.Singleton.IsServer` instead. Same family: NetworkBehaviour
index/order must match between prefabs (removing a component from ONE player
prefab but not the other breaks client sync).

### Team-based spawning: identity = prefab + spawn point + team, atomically

Team switch/shuffle must respawn the player (soft lobby reset has no scene
reload to do it for you): despawn, re-read team, instantiate the team's
prefab at the team's spawn points. The default-team assignment must only
apply to players with NO team yet, or it reverts switch/shuffle choices.
