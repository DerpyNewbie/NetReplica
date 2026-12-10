# NetReplica Basic Demo

A small world with a station for each NetReplica feature. It needs nothing besides NetReplica and the VRChat
Worlds SDK.

## Setup

1. Import **TMP Essential Resources** (Window > TextMeshPro > Import TMP Essential Resources) if the project
   doesn't have them yet.
2. Open `NetReplicaSample.unity`.
3. Test it with **Build & Test** using two or more clients (VRChat SDK > Show Control Panel > Builder, set the
   number of clients), or upload it. Play mode with ClientSim works too, but shows only one player.

Network ids, event tables and the spawnable list are baked when the scene is saved or play mode starts.

## Stations

| Station | Shows | Script |
| --- | --- | --- |
| Replicated Events | Use the cube: a random color goes to everyone as a typed `Color` argument. A plain event, so late joiners don't get it. | `SampleColorCube` |
| Versioned State | Blue adds one, red resets. Every client settles on the same number, late joiners included. | `SampleCounter` |
| Ownership | Use the pad to own it. The bell pings whoever owns it through `ReplicaEventTarget.Owner`. | `SampleOwnershipPad` |
| Spawning | Green spawns a crate or, one time in four, a ball, through a `ReplicatedSpawner`. Red despawns them through a `ReplicatedDespawner`. They are pickups: grab, throw and hand them over, and everyone sees who holds them and where they land. Picking one up makes it yours; use it while holding it to despawn it. | `SampleScatterSpawn`, `SampleSpawnedObject`, `ReplicatedVRCPickup` |
| Body Anchors & Hands | In the mirror on the left: the `BodyAnchors` prefab puts markers on your hips and thighs, and `SampleHands` puts small spheres on your hands. | `ReplicatedBoneAnchor`, `ReplicatedHand` |

Turn around from the spawn point for the debug menu. It lists every replica with its events and owner, runs a
desync check, and simulates latency on your client.

`SampleButton` only relays a local Interact to another behaviour; it doesn't network anything itself.

## Notes

- The sample's prefabs (`SampleCrate`, `SampleBall`) have a `ReplicatedObject` on their root, so while the sample
  is in the project they are in the spawnable list of every scene with a `NetReplicaManager`. Delete the sample
  folder when you're done with it.
- The scripts are in their own assembly, `DerpyNewbie.NetReplica.Samples`.
