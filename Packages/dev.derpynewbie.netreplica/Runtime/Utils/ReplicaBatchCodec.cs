using System;
using JetBrains.Annotations;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Wire format of a NetReplica frame batch (payload of NetReplicaManager._ReceiveBatch), and the send-rate ring
    /// the manager uses to cap batches per second.
    /// </summary>
    /// <remarks>
    /// <para>A batch is a sequence of records, with no batch header. Each record is:</para>
    /// <list type="table">
    /// <item><term>network id</term><description>zigzag varint (int64)</description></item>
    /// <item><term>behaviour id</term><description>varint; <see cref="ManagerBehaviourId"/> marks a manager record</description></item>
    /// <item><term>event index</term><description>1 byte</description></item>
    /// <item><term>flags</term><description>1 byte, bit 0 = <see cref="FlagOwnerOnly"/></description></item>
    /// <item><term>payload length</term><description>varint</description></item>
    /// <item><term>payload</term><description>the bytes</description></item>
    /// </list>
    /// <para>
    /// A varint is the value in groups of 7 bits, least significant first, with the top bit of each byte set when
    /// another byte follows (at most 10 bytes). Everything is done on <c>long</c> with masked shifts, since Udon
    /// throws on out-of-range casts. Reading bounds-checks every byte and returns -1 on malformed input instead of
    /// throwing, since an exception would halt the receiving UdonBehaviour.
    /// </para>
    /// <para>
    /// Results that have more than one value are written into a caller-owned <c>long[]</c>, because UdonSharp
    /// doesn't support out parameters on user methods.
    /// </para>
    /// </remarks>
    public static class ReplicaBatchCodec
    {
        /// <summary>
        /// A batch is flushed before it passes this size. VRChat splits a payload over 1024 bytes into several
        /// internal events, each counting toward the rate limit, so this leaves room for its own overhead.
        /// </summary>
        public const int MaxBatchSize = 1000;

        /// <summary>Record flag: only the owner of the target replica handles it.</summary>
        public const int FlagOwnerOnly = 1;

        /// <summary>Behaviour id of records meant for the manager itself (ownership, spawns, despawns).</summary>
        public const int ManagerBehaviourId = 0;

        public const int MaxVarIntSize = 10;
        public const int MaxEventIndex = 255;

        // Indices into the header array filled by ReadRecordHeader
        public const int HeaderNetworkId = 0;
        public const int HeaderBehaviourId = 1;
        public const int HeaderEventIndex = 2;
        public const int HeaderFlags = 3;
        public const int HeaderPayloadOffset = 4;
        public const int HeaderPayloadLength = 5;
        public const int HeaderSize = 6;

        /// <summary>Clears the sign-extended top 7 bits after an arithmetic shift right by 7.</summary>
        private const long ShiftRight7Mask = 0x01FFFFFFFFFFFFFFL;

        #region Varints

        /// <summary>Maps signed to unsigned so small negative numbers stay short: 0, -1, 1, -2 -> 0, 1, 2, 3.</summary>
        [PublicAPI]
        public static long ZigZagEncode(long value)
        {
            return (value << 1) ^ (value >> 63);
        }

        [PublicAPI]
        public static long ZigZagDecode(long value)
        {
            return ((value >> 1) & long.MaxValue) ^ -(value & 1);
        }

        /// <summary>Bytes needed for <paramref name="value"/> as an unsigned varint (the bit pattern is read as unsigned).</summary>
        [PublicAPI]
        public static int GetVarIntSize(long value)
        {
            var size = 1;
            while ((value & ~0x7FL) != 0)
            {
                value = (value >> 7) & ShiftRight7Mask;
                size++;
            }

            return size;
        }

        /// <summary>Writes <paramref name="value"/> as an unsigned varint. Returns the offset after it.</summary>
        [PublicAPI]
        public static int WriteVarInt(byte[] data, int offset, long value)
        {
            while ((value & ~0x7FL) != 0)
            {
                data[offset++] = (byte)((value & 0x7F) | 0x80);
                value = (value >> 7) & ShiftRight7Mask;
            }

            data[offset++] = (byte)(value & 0x7F);
            return offset;
        }

        /// <summary>
        /// Reads an unsigned varint at <paramref name="offset"/> into <paramref name="result"/>[<paramref name="resultIndex"/>].
        /// Returns the offset after it, or -1 if it runs past <paramref name="end"/> or is longer than 64 bits.
        /// </summary>
        [PublicAPI]
        public static int ReadVarInt(byte[] data, int offset, int end, long[] result, int resultIndex)
        {
            long value = 0;
            for (var i = 0; i < MaxVarIntSize; i++)
            {
                if (offset >= end) return -1;
                var b = data[offset++];
                var shift = i * 7;
                // The 10th byte holds only the 64th bit
                if (i == MaxVarIntSize - 1 && (b & 0xFE) != 0) return -1;
                value |= (long)(b & 0x7F) << shift;
                if ((b & 0x80) == 0)
                {
                    result[resultIndex] = value;
                    return offset;
                }
            }

            return -1;
        }

        #endregion

        #region Records

        /// <summary>Bytes a record takes in a batch.</summary>
        [PublicAPI]
        public static int GetRecordSize(long networkId, int behaviourId, int payloadLength)
        {
            return GetVarIntSize(ZigZagEncode(networkId)) + GetVarIntSize(behaviourId) + 2 +
                   GetVarIntSize(payloadLength) + payloadLength;
        }

        /// <summary>
        /// Writes one record at <paramref name="offset"/>; the caller makes sure it fits (see <see cref="GetRecordSize"/>).
        /// <paramref name="behaviourId"/> must not be negative and <paramref name="eventIndex"/> must fit in a byte.
        /// </summary>
        /// <returns>The offset after the record.</returns>
        [PublicAPI]
        public static int WriteRecord(byte[] data, int offset, long networkId, int behaviourId, int eventIndex,
            int flags, [CanBeNull] byte[] payload)
        {
            var length = payload == null ? 0 : payload.Length;
            offset = WriteVarInt(data, offset, ZigZagEncode(networkId));
            offset = WriteVarInt(data, offset, behaviourId);
            data[offset++] = (byte)(eventIndex & 0xFF);
            data[offset++] = (byte)(flags & 0xFF);
            offset = WriteVarInt(data, offset, length);
            if (length != 0)
            {
                Array.Copy(payload, 0, data, offset, length);
                offset += length;
            }

            return offset;
        }

        /// <summary>
        /// Reads the record header at <paramref name="offset"/> into <paramref name="header"/> (indexed by the
        /// Header* constants, at least <see cref="HeaderSize"/> long).
        /// </summary>
        /// <returns>The offset of the next record, or -1 if the record is malformed or runs past the end.</returns>
        [PublicAPI]
        public static int ReadRecordHeader([CanBeNull] byte[] data, int offset, long[] header)
        {
            if (data == null || offset < 0) return -1;
            var end = data.Length;

            offset = ReadVarInt(data, offset, end, header, HeaderNetworkId);
            if (offset < 0) return -1;
            header[HeaderNetworkId] = ZigZagDecode(header[HeaderNetworkId]);

            offset = ReadVarInt(data, offset, end, header, HeaderBehaviourId);
            if (offset < 0 || header[HeaderBehaviourId] < 0 || header[HeaderBehaviourId] > int.MaxValue) return -1;

            if (offset + 2 > end) return -1;
            header[HeaderEventIndex] = data[offset++];
            header[HeaderFlags] = data[offset++];

            offset = ReadVarInt(data, offset, end, header, HeaderPayloadLength);
            if (offset < 0) return -1;
            var length = header[HeaderPayloadLength];
            if (length < 0 || length > end - offset) return -1;

            header[HeaderPayloadOffset] = offset;
            return offset + (int)length;
        }

        /// <summary>Copies the payload of the record whose header was read by <see cref="ReadRecordHeader"/>.</summary>
        [PublicAPI]
        public static byte[] CopyPayload(byte[] data, long[] header)
        {
            var length = (int)header[HeaderPayloadLength];
            var payload = new byte[length];
            if (length != 0) Array.Copy(data, (int)header[HeaderPayloadOffset], payload, 0, length);
            return payload;
        }

        /// <summary>Number of records in <paramref name="data"/>, or -1 if any record is malformed.</summary>
        [PublicAPI]
        public static int CountRecords([CanBeNull] byte[] data)
        {
            if (data == null) return -1;
            var header = new long[HeaderSize];
            var count = 0;
            var offset = 0;
            while (offset < data.Length)
            {
                offset = ReadRecordHeader(data, offset, header);
                if (offset < 0) return -1;
                count++;
            }

            return count;
        }

        #endregion

        #region Send rate

        /// <summary>
        /// A ring of the last N send times, oldest at <paramref name="head"/>. Fill it with a value far in the past
        /// (see <see cref="CreateSendTimes"/>) so a fresh ring has every slot free.
        /// </summary>
        /// <returns>Whether one more batch can go out at <paramref name="now"/> without passing N per second.</returns>
        [PublicAPI]
        public static bool HasFreeSendSlot(float[] sendTimes, int head, float now)
        {
            return now - sendTimes[head] >= 1f;
        }

        /// <summary>Records a send at <paramref name="now"/>. Returns the new head.</summary>
        [PublicAPI]
        public static int RecordSend(float[] sendTimes, int head, float now)
        {
            sendTimes[head] = now;
            return (head + 1) % sendTimes.Length;
        }

        /// <summary>An empty send ring allowing <paramref name="perSecond"/> batches per second.</summary>
        [PublicAPI]
        public static float[] CreateSendTimes(int perSecond)
        {
            var times = new float[perSecond];
            for (var i = 0; i < times.Length; i++) times[i] = -1000f;
            return times;
        }

        #endregion
    }
}
