using System;
using JetBrains.Annotations;
using UnityEngine;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// 32-bit FNV-1a checksum of replicated state, for the desync checker: clients that agree on a replica's state
    /// get the same checksum.
    /// </summary>
    /// <remarks>
    /// The checksum is kept in a <c>long</c> between 0 and 2^32 - 1, so the multiply never overflows: Udon may throw
    /// on overflow or on an out-of-range cast. Start from <see cref="Seed"/> and mix each value in a fixed order.
    /// Floats are mixed by their bits, which is exact here: replicated floats arrive bit-identical through
    /// <see cref="ReplicatedEventCodec"/>.
    /// </remarks>
    public static class ReplicaChecksum
    {
        public const long Seed = 2166136261L;
        private const long Prime = 16777619L;
        private const long Mask = 0xFFFFFFFFL;

        [PublicAPI]
        public static long MixByte(long hash, int value)
        {
            return ((hash ^ (value & 0xFF)) * Prime) & Mask;
        }

        [PublicAPI]
        public static long Mix(long hash, int value)
        {
            hash = MixByte(hash, value);
            hash = MixByte(hash, value >> 8);
            hash = MixByte(hash, value >> 16);
            return MixByte(hash, value >> 24);
        }

        [PublicAPI]
        public static long MixLong(long hash, long value)
        {
            for (var i = 0; i < 8; i++) hash = MixByte(hash, (int)((value >> (8 * i)) & 0xFF));
            return hash;
        }

        [PublicAPI]
        public static long MixBool(long hash, bool value)
        {
            return MixByte(hash, value ? 1 : 0);
        }

        [PublicAPI]
        public static long MixFloat(long hash, float value)
        {
            var bytes = BitConverter.GetBytes(value);
            for (var i = 0; i < bytes.Length; i++) hash = MixByte(hash, bytes[i]);
            return hash;
        }

        [PublicAPI]
        public static long MixVector3(long hash, Vector3 value)
        {
            hash = MixFloat(hash, value.x);
            hash = MixFloat(hash, value.y);
            return MixFloat(hash, value.z);
        }

        /// <summary>
        /// Adds <paramref name="part"/> to <paramref name="total"/> in a way that doesn't depend on order, for
        /// combining parts whose order may differ between clients (e.g. a replica's behaviours).
        /// </summary>
        [PublicAPI]
        public static long CombineUnordered(long total, long part)
        {
            return (total + part) & Mask;
        }

        [PublicAPI]
        public static long MixQuaternion(long hash, Quaternion value)
        {
            hash = MixFloat(hash, value.x);
            hash = MixFloat(hash, value.y);
            hash = MixFloat(hash, value.z);
            return MixFloat(hash, value.w);
        }
    }
}
