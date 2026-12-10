# NetReplica

Event-based networking for VRChat worlds written in UdonSharp. Objects don't sync variables: every change travels
as a typed replicated event through one `NetReplicaManager`, which batches what a client sends each frame and keeps
every client agreeing on ids, owners and state, late joiners included.

## Requirements

- Unity 6000.0
- VRChat Worlds SDK **3.11.0-beta.1** or later

> [!IMPORTANT]
> NetReplica targets the VRChat SDK 3.11 beta, the first SDK on Unity 6. It can't be installed into projects on the
> stable SDK (3.10.x, Unity 2022.3). Opt in to beta SDK versions in the VRChat Creator Companion to use it. A patch
> release will follow once SDK 3.11 is stable.

## Features

- **Replicated events**: mark a method `[ReplicatedEvent]` and call it on other clients with typed arguments.
- **Ownership** that doesn't depend on VRChat object ownership: versioned transfers that every client settles the
  same way.
- **Runtime spawning and despawning** of prefabs or scene objects, kept in step for late joiners.
- **Versioned state** for behaviours whose state late joiners need.
- **Body anchors**: holsters, slings and other per-player points that follow a humanoid bone.
- **Pickups**: `ReplicatedVRCPickup` shows who holds a `VRCPickup` and where it lands, without VRC Object Sync.
- **Debug tools**: an event log, an in-world debug menu, a desync checker and a local network simulation.

## Quick start

1. Add a `ReplicatedObject` to a GameObject. A `NetReplicaManager` is created in the scene if there is none.
2. Write a behaviour that derives from `ReplicatedBehaviour` and put it on that object or below it:

   ```csharp
   using DerpyNewbie.NetReplica;
   using UnityEngine;

   public class Door : ReplicatedBehaviour
   {
       public void Toggle() => SendReplicatedEvent(ReplicaEventTarget.All, nameof(SetOpen), !_open);

       private bool _open;

       [ReplicatedEvent]
       public void SetOpen(bool open)
       {
           _open = open;
           transform.localRotation = Quaternion.Euler(0, open ? 90 : 0, 0);
       }
   }
   ```

3. Save the scene. Network ids and event tables are baked on scene save and when entering play mode, or from
   **Tools > NetReplica > Assign Network Ids**.

`ReplicatedBehaviour`s must not declare `[UdonSynced]` fields or set a sync mode; the editor reports an error if
they do.

## Sample

Import **Basic Demo** from the NetReplica entry in the Package Manager (**Samples** tab), then open
`NetReplicaSample.unity`. It has a station for each feature, and the debug menu, and works on its own: test it with
**Build & Test** using two or more clients, or upload it. See the sample's README for what each station shows.

## Spawning

Any prefab with a `ReplicatedObject` on its root is spawnable. Call `NetReplicaManager.Spawn(prefab, position,
rotation)` on one client, or use the `ReplicatedSpawner` and `ReplicatedDespawner` components.

## Pickups

Add a `ReplicatedVRCPickup` next to a `VRCPickup` (and its Rigidbody), under a `ReplicatedObject`, and leave out
VRC Object Sync. Grabbing it takes the ReplicatedObject over and tells everyone which hand holds it; they place it
at that hand each frame, so holding costs no bandwidth. A drop sends the pose and velocity, each client simulates
the fall, and the dropper sends the resting pose once the rigidbody sleeps. Give players `ReplicatedHand`s
(PlayerObjects) for the held object to sit where its holder sees it; without them, others use the hand's tracking
data.

## Debugging

Drop the `NetReplicaDebugMenu` prefab into the scene to see every replica, its events and ownership, run a desync
check, and simulate latency. The menu uses TextMeshPro: import the TMP Essential Resources first.

## License

[MIT](LICENSE.md)
