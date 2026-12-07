# Netcode Persistence & Saved Network Variables

Declarative, host-authoritative persistence built on Unity Netcode for GameObjects (NGO) and MemoryPack. No per-component `*SaveData` DTOs or `ISerializedObject` boilerplate.

---

## How It Works

* **Single field, dual role:** NGO automatically discovers any field inheriting from `NetworkVariableBase`. `EntityStateSerializer` automatically discovers any field implementing `IPersistentField` (walking the full inheritance chain and caching reflection metadata per `Type`).
* **Unified reactive lifecycle (`Bind` / `OnAnyChange`):** `SavedNetworkVariable<T>`, `SavedMemoryPackNetVar<T>`, and `SavedActorRefNetVar` expose `Bind(...)` and `OnAnyChange(T value, NetVarChangeSource source)` so a single subscription handles local initialization (`LocalInit`), spawn/late-join network sync (`NetworkSync`), live gameplay updates (`Live`), and snapshot restoration (`Restore`, including unchanged values and remote client deltas during a server load). Use `source.IsInstant()` (`source != NetVarChangeSource.Live`) to snap visuals and mute SFX/transitions when applying non-live state.
* **Two-pass restore (Server/Host only):**
1. **Capture:** `EntityStateSerializer.Capture` scans `[SerializedTypeId]` components and writes a flat `EntityStateSnapshot` (`TypeId -> SaveKey -> byte[]`).
2. **Pass 1 — Restore:** After scene reload and actor spawn (preserving original `UUID`s), components run `IPersistentLifecycle.OnBeforeRestore()`, then `IPersistentField.RestoreBytes(byte[])` sorted by `RestoreOrder`, then `OnAfterRestore()`. Missing keys receive `Array.Empty<byte>()` so scene actors reset stale state.
3. **Pass 2 — Link:** `IPersistentFieldLinker.ResolveReferences(IIDRegistry)` resolves cross-entity references (`UUID` → `IActor` → `NetworkObjectReference`).



---

## Integration (Already done in SandboxGameFramework)

1. **Service:** Attach `WorldPersistenceService` to `GameInstance` (`DontDestroyOnLoad`) so restore coroutines survive `LoadSceneMode.Single`.
2. **Actors:** Implement `IPersistentActor` (`IsPersistent => true`).
    * **Scene actors:** Tracked deterministically via `NetworkObject.PrefabIdHash` (destroyed ones use tombstones).
    * **Dynamic actors:** Must define a valid `ResourcePath` under `Resources/`.
3. **Component ID:** Any component declaring an `IPersistentField` **must** carry `[SerializedTypeId("domain.name")]`.
4. **Formatters:** `MemoryPackNetcodeFormatters` auto-registers `FixedString32Bytes`, `FixedString64Bytes`, and `FixedString128Bytes` at `SubsystemRegistration`.

---

## Choosing a Wrapper

| Need | Wrapper | Pass |
| --- | --- | --- |
| Replace `NetworkVariable<T>` (primitives, enums, `Vector3`, `FixedString`) | `SavedNetworkVariable<T>` | 1 |
| Replicate + save a `[MemoryPackable]` class/struct or `List<T>` | `SavedMemoryPackNetVar<T>` | 1 |
| Replicate + save an `IActor` reference (`NetworkObjectReference`) | `SavedActorRefNetVar` | 2 |
| Replace `NetworkList<T>` (values or actor references) | `SavedNetworkList<TNet, TSave>` | 1 or 2 |
| Save a plain `MonoBehaviour` field or derived state (no networking) | `SavedProperty<T>` | 1 |

---

## Examples

### 1. Replace `NetworkVariable<T>` (`SavedNetworkVariable<T>`)

```csharp
[SerializedTypeId("sgf.vehicles.lift")]
public class VehicleLiftComponent : NetBehaviour, IEntityComponent
{
    private readonly SavedNetworkVariable<float> _liftProgress = new("lift_progress", 0f);

    private void Awake()
    {
        _liftProgress.Sanitize = Mathf.Clamp01; // Optional
        _liftProgress.Bind(ApplyLiftPosition);  // Handles Awake, late-join, live updates, and load
    }
}
```

Use the `(value, source)` overload when you need to distinguish instant state sync/restore (`source.IsInstant()`) from live gameplay animations (`ChristmasGiftAnimatorState`):

```csharp
_netTargetStep.Bind((step, source) =>
{
    if (source.IsInstant()) SnapToStepLocal(step);
    else if (!IsServer) ApplyTargetStepLocal(step);
}, invokeImmediately: false);
```

### 2. Replicate & Save `[MemoryPackable]` Data (`SavedMemoryPackNetVar<T>`)

```csharp
[MemoryPackable(GenerateType.VersionTolerant)]
public partial class KartCustomizationState
{
    [MemoryPackOrder(0)] public string PaintId = "default";
    [MemoryPackOrder(1)] public List<string> UnlockedStickers = new();
}

[SerializedTypeId("game.kart.customization")]
public class KartCustomizationComponent : NetBehaviour, IEntityComponent
{
    private readonly SavedMemoryPackNetVar<KartCustomizationState> _state =
        new("customization", defaultFactory: () => new KartCustomizationState());

    private void Awake()
    {
        _state.Bind(ApplyCustomization);
    }

    public void Server_UnlockSticker(string id)
    {
        if (!IsServer) return;
        // Use Modify() for reference types so NGO marks the NetworkVariable dirty
        _state.Modify(s => { if (!s.UnlockedStickers.Contains(id)) s.UnlockedStickers.Add(id); });
    }
}
```

### 3. Actor Reference (`SavedActorRefNetVar`)

```csharp
[SerializedTypeId("sgf.interaction.pickable")]
public class PickableComponent : NetBehaviour, IEntityComponent
{
    private readonly SavedActorRefNetVar _netHolderRef = new("holder_uuid");

    private void Awake()
    {
        _netHolderRef.OnCleared += () => { _serverClaimed = false; _currentHolderPicker = null; };
        _netHolderRef.OnBeforeLinkAssign += holder => { (Entity as IActor)?.SetOwner(holder); _serverClaimed = true; };
        _netHolderRef.Bind(
            (holderRef, source) => ApplyHolderFromNetworkRef(holderRef, fireEvents: !source.IsInstant()),
            invokeImmediately: false);
    }
}
```

### 4. `NetworkList` (`SavedNetworkList<TNet, TSave>`)

Use `BindImmediate` for plain values (Pass 1) or `BindLinked` when elements reference entities (Pass 2):

```csharp
[SerializedTypeId("sgf.socket.surface")]
public class SurfaceSocket : InteractableItemReceiver, IPersistentLifecycle
{
    private readonly SavedNetworkList<StackedItemNetEntry, SurfaceSocketSavedItem> _netStackedItems =
        new("stacked_items");

    private void Awake()
    {
        _netStackedItems.BindLinked(
            toSave: entry =>
            {
                IActor? actor = entry.ItemRef.GetActorFromNetworkObject();
                return actor != null && actor.IsAlive()
                    ? (true, new SurfaceSocketSavedItem { ItemUuid = actor.UUID, CellX = entry.CellX, CellZ = entry.CellZ })
                    : (false, default!);
            },
            fromSave: (saved, registry) =>
            {
                IActor? actor = registry.GetByID<IActor>(saved.ItemUuid);
                NetworkObject? netObj = actor != null && actor.IsAlive() ? actor.GetNetworkObject() : null;
                return netObj != null && netObj.IsSpawned
                    ? (true, new StackedItemNetEntry { ItemRef = netObj, CellX = saved.CellX, CellZ = saved.CellZ })
                    : (false, default);
            });
    }

    public void OnBeforeRestore() => ReleaseAllLocalStacks();
}

```

### 5. Non-Networked `MonoBehaviour` (`SavedProperty<T>`)

Keeps `[SerializeField]` intact in the Unity Inspector:

```csharp
[SerializedTypeId("game.christmas_gift.skin")]
public class ChristmasGiftSkinManager : MonoBehaviour, IEntityComponent
{
    [SerializeField] private int activeSkinIndex = 0;
    private readonly SavedProperty<int> _savedSkinIndex = new("skin_index", defaultValue: 0);

    private void Awake()
    {
        AutoResolveRenderers();
        _savedSkinIndex.Bind(() => activeSkinIndex, SetActiveSkin);
        ApplySkin(activeSkinIndex);
    }
}

```

### 6. Restore Ordering (`RestoreOrder` + `IPersistentLifecycle`)

```csharp
private readonly SavedNetworkList<FixedString64Bytes, string> _completedIds = new("completed_ids", restoreOrder: 0);
private readonly SavedProperty<List<ActiveMissionEntry>> _activeMissions = new("active_missions", new(), restoreOrder: 1);

public void OnBeforeRestore()
{
    DeactivateAllLocalSteps();
    _completedCache.Clear();
}

```

---

## Rules & Gotchas

* **Field initializers only — never constructors:** Always instantiate `Saved*` fields inline (`private readonly SavedNetworkVariable<int> _x = new("key", 0);`) and wire hooks (`Sanitize`, `Bind`) in `Awake()`. Instantiating a `NetworkVariableBase` inside `Awake()`/`Start()` breaks NGO discovery; writing constructors on `MonoBehaviour`s risks off-thread Unity calls.
* **Instant vs. live transitions:** Use `source.IsInstant()` inside `Bind((val, source) => ...)` to snap visuals and suppress animations/SFX during `LocalInit`, `NetworkSync`, and `Restore` (works on both host and remote clients via the per-delta restore flag).
* **Injected dependencies & `Bind` timing:** Pass `invokeImmediately: false` when binding in `Awake()` if your handler relies on `InjectEntityDependencies()` (which only runs in `Start()` / `OnNetworkSpawn()`), or call `Bind` inside `OnNetworkSpawn()` after injection.
* **Pair `Bind` / `Unbind` in `OnNetworkSpawn`:** A `Bind` registered in `Awake()` does not need `Unbind` in `OnDestroy`, but a `Bind` registered in `OnNetworkSpawn()` must call `Unbind` in `OnNetworkDespawn()` to avoid duplicate subscriptions on pooled/respawned objects.
* **Stable IDs:** Never rename `[SerializedTypeId("...")]` or `SaveKey` strings once saves exist, and keep `SaveKey` unique within a component's inheritance hierarchy.
* **Reference-type mutations:** Mutating a `List` or field inside `SavedMemoryPackNetVar<T>` directly does not replicate. Always use `_var.Modify(...)` or `_var.MarkDirty()`.
* **Debugging:** Run `save_inspect <slot>` in the in-game console to dump saved `TypeId`s, `SaveKey`s, and payload byte sizes.