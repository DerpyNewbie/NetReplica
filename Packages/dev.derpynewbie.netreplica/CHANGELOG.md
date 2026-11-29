# Changelog

All notable changes to this package are documented here. The format follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/), and the package uses
[Semantic Versioning](https://semver.org/).

## [0.1.0] - 2026-11-29

First public release. Requires VRChat Worlds SDK 3.11.0-beta.1 or later on Unity 6000.0; the stable SDK
(3.10.x on Unity 2022.3) is not supported.

### Added

- `NetReplicaManager`: routes replica events in rate-limited frame batches, tracks ownership with versions,
  spawns and despawns objects at runtime (late joiners included), and runs an optional desync check.
- `ReplicatedObject`: a GameObject addressable by network id, with per-player support for PlayerObjects.
- `ReplicatedBehaviour` and `[ReplicatedEvent]`: typed method calls on other clients, with versioned state for
  late joiners.
- `ReplicatedBoneAnchor`: per-player attachment points that follow a humanoid bone on every client.
- `ReplicatedHand`: per-player hand replicas for VR and desktop players.
- `ReplicatedSpawner` and `ReplicatedDespawner`: drop-in components for weighted spawning and despawning.
- Editor tooling that assigns network ids, bakes event tables and spawnable lists on scene save and play.
- Debug tools: `NetReplicaDebugLog`, the `NetReplicaDebugMenu` prefab, and a local network simulation
  (latency, jitter, record shuffling).
