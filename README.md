# NetReplica

Event-based networking library for VRChat, made with UdonSharp.

## Features

- Call methods on other clients with typed arguments, by marking them `[ReplicatedEvent]`.
- All events go through one `NetReplicaManager`, batched per frame. No `[UdonSynced]` variables needed!
- Ownership that doesn't depend on VRChat object ownership, using versioned transfers.
- Spawn / despawn prefabs at runtime, using `NetReplicaManager.Spawn()` or `ReplicatedSpawner` / `ReplicatedDespawner`.
- Versioned state for late joiners, by overriding `SendFullState()`.
- Per-player holsters, slings and such that follow a humanoid bone, using `ReplicatedBoneAnchor`.
- Per-player hands for VR and desktop players, using `ReplicatedHand`.
- Debug tools: event log, in-world debug menu, desync checker and local network simulation (latency, jitter, shuffling).

## How to Import

> [!IMPORTANT]
> NetReplica requires VRChat Worlds SDK **3.11.0-beta.1** or later (Unity 6000.0).
> Stable SDK (3.10.x, Unity 2022.3) is not supported. Opt in to beta SDK versions in VCC to use it.

### Import using VCC

1. Open this [link](https://derpynewbie.github.io/vpm-repos/) and add repository to your VCC.
2. Add NetReplica package from DerpyNewbie repos
3. Done!

### Import using unitypackage

1. Open [releases](https://github.com/DerpyNewbie/NetReplica/releases)
2. Download unitypackage in assets.
3. Import downloaded unitypackage to your project.
4. Done!

## FAQ

### Q. Where is the proper documentation?

I'm lazy, so there's no proper documentation yet. Check out the
[package README](Packages/dev.derpynewbie.netreplica/README.md) for a quick start.

### Q. How do I write replicated behaviours?

Add `ReplicatedObject` to a GameObject, Extend `ReplicatedBehaviour` and put it on that object (or below it),
Mark methods with `[ReplicatedEvent]`, Call them with `SendReplicatedEvent()`, Done!

```csharp
using DerpyNewbie.NetReplica;
using UnityEngine;

public class Door : ReplicatedBehaviour
{
    private bool _open;

    public void Toggle() => SendReplicatedEvent(ReplicaEventTarget.All, nameof(SetOpen), !_open);

    [ReplicatedEvent]
    public void SetOpen(bool open)
    {
        _open = open;
        transform.localRotation = Quaternion.Euler(0, open ? 90 : 0, 0);
    }
}
```

`NetReplicaManager` is created automatically when there is none. Network ids and event tables are baked on scene
save and when entering play mode, or from `Tools/NetReplica/Assign Network Ids`.

### Q. Can I use `[UdonSynced]` in `ReplicatedBehaviour`?

No. `ReplicatedBehaviour` must not declare `[UdonSynced]` fields or set a sync mode. Editor will report an error if
they do.

### Q. How do I debug it?

Drop `NetReplicaDebugMenu` prefab into the scene. It shows every replica, its events and ownership, and lets you run
desync check or simulate latency. The menu uses TextMeshPro, so import TMP Essential Resources first.

## License

[MIT](Packages/dev.derpynewbie.netreplica/LICENSE.md)
