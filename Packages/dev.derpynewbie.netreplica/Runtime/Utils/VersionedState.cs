using JetBrains.Annotations;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// The one ordering rule for replicated state: a change is applied only if it is newer, meaning a higher
    /// version, or the same version written by a higher player id. Every client compares the same way, so they all
    /// settle on the same state whatever order changes arrive in.
    /// </summary>
    /// <remarks>
    /// Used by <see cref="ReplicatedBehaviour"/>'s versioned state and by <see cref="ReplicatedObject"/>'s ownership.
    /// </remarks>
    public static class VersionedState
    {
        /// <summary>Whether (<paramref name="version"/>, <paramref name="writer"/>) is newer than the current one.</summary>
        [PublicAPI]
        public static bool IsNewer(int version, int writer, int currentVersion, int currentWriter)
        {
            return version > currentVersion || (version == currentVersion && writer > currentWriter);
        }
    }
}
