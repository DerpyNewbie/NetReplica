using System;
using System.Text;
using JetBrains.Annotations;
using UnityEngine;
using VRC.SDK3.Data;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Binary encoding for replicated event arguments (the payload of a record in a NetReplica frame batch, see <see cref="ReplicaBatchCodec"/>).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The receiver already knows every parameter's type from the baked event table, so the payload carries no
    /// type information: just each value, in parameter order.
    /// </para>
    /// <list type="table">
    /// <item><term>bool, byte</term><description>1 byte</description></item>
    /// <item><term>sbyte, short, ushort</term><description>2 bytes (sbyte widened to short)</description></item>
    /// <item><term>int, uint, float</term><description>4 bytes</description></item>
    /// <item><term>long, ulong, double</term><description>8 bytes</description></item>
    /// <item><term>Vector2 / Vector3 / Vector4, Quaternion, Color</term><description>8 / 12 / 16 bytes of floats</description></item>
    /// <item><term>string</term><description>int32 byte length (-1 for null) + UTF-8</description></item>
    /// <item><term>DataList, DataDictionary</term><description>as a string holding its JSON (-1 for null)</description></item>
    /// <item><term>byte[]</term><description>int32 length (-1 for null) + the bytes</description></item>
    /// </list>
    /// <para>
    /// Multi-byte values use the platform byte order of <see cref="BitConverter"/>; every VRChat client platform
    /// is little-endian. Decoding bounds-checks every read and returns null on malformed input instead of throwing,
    /// since an exception would halt the receiving UdonBehaviour.
    /// </para>
    /// </remarks>
    public static class ReplicatedEventCodec
    {
        #region Type tags (also baked by the editor)

        public const int ArgNull = 0;
        public const int ArgBool = 1;
        public const int ArgSByte = 2;
        public const int ArgByte = 3;
        public const int ArgShort = 4;
        public const int ArgUShort = 5;
        public const int ArgInt = 6;
        public const int ArgUInt = 7;
        public const int ArgLong = 8;
        public const int ArgULong = 9;
        public const int ArgFloat = 10;
        public const int ArgDouble = 11;
        public const int ArgString = 12;
        public const int ArgVector2 = 13;
        public const int ArgVector3 = 14;
        public const int ArgVector4 = 15;
        public const int ArgQuaternion = 16;
        public const int ArgColor = 17;
        public const int ArgDataList = 18;
        public const int ArgDataDictionary = 19;
        public const int ArgByteArray = 20;
        public const int ArgUnsupported = -1;

        #endregion

        /// <summary>Tag for a parameter or value type, or <see cref="ArgUnsupported"/>.</summary>
        [PublicAPI]
        public static int GetTagForType(Type type)
        {
            if (type == typeof(bool)) return ArgBool;
            if (type == typeof(sbyte)) return ArgSByte;
            if (type == typeof(byte)) return ArgByte;
            if (type == typeof(short)) return ArgShort;
            if (type == typeof(ushort)) return ArgUShort;
            if (type == typeof(int)) return ArgInt;
            if (type == typeof(uint)) return ArgUInt;
            if (type == typeof(long)) return ArgLong;
            if (type == typeof(ulong)) return ArgULong;
            if (type == typeof(float)) return ArgFloat;
            if (type == typeof(double)) return ArgDouble;
            if (type == typeof(string)) return ArgString;
            if (type == typeof(Vector2)) return ArgVector2;
            if (type == typeof(Vector3)) return ArgVector3;
            if (type == typeof(Vector4)) return ArgVector4;
            if (type == typeof(Quaternion)) return ArgQuaternion;
            if (type == typeof(Color)) return ArgColor;
            if (type == typeof(DataList)) return ArgDataList;
            if (type == typeof(DataDictionary)) return ArgDataDictionary;
            if (type == typeof(byte[])) return ArgByteArray;
            return ArgUnsupported;
        }

        /// <summary>Tag for a runtime value. <see cref="ArgNull"/> for null.</summary>
        [PublicAPI]
        public static int GetTag([CanBeNull] object value)
        {
            return value == null ? ArgNull : GetTagForType(value.GetType());
        }

        /// <summary>Whether a parameter with <paramref name="tag"/> can hold null.</summary>
        [PublicAPI]
        public static bool IsNullableTag(int tag)
        {
            return tag == ArgString || tag == ArgDataList || tag == ArgDataDictionary || tag == ArgByteArray;
        }

        #region Encode

        /// <summary>
        /// Encodes <paramref name="args"/> as the parameters <c>tags[tagStart .. tagStart + args.Length)</c>.
        /// Values must already match their tags (or be null for nullable tags). Returns null on failure.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public static byte[] Encode(object[] args, int[] tags, int tagStart)
        {
            if (args == null || args.Length == 0) return new byte[0];

            // Variable-length values are converted once and reused by the write pass
            var blobs = new object[args.Length];
            var size = 0;
            for (var i = 0; i < args.Length; i++)
            {
                var tag = tags[tagStart + i];
                var fixedSize = GetFixedSize(tag);
                if (fixedSize >= 0)
                {
                    size += fixedSize;
                    continue;
                }

                if (tag == ArgByteArray)
                {
                    var raw = (byte[])args[i];
                    blobs[i] = raw;
                    size += 4 + (raw == null ? 0 : raw.Length);
                    continue;
                }

                var text = ToText(args[i], tag);
                if (text == null && args[i] != null) return null;

                var bytes = text == null ? null : Encoding.UTF8.GetBytes(text);
                blobs[i] = bytes;
                size += 4 + (bytes == null ? 0 : bytes.Length);
            }

            var data = new byte[size];
            var offset = 0;
            for (var i = 0; i < args.Length; i++)
            {
                offset = WriteValue(data, offset, tags[tagStart + i], args[i], (byte[])blobs[i]);
                if (offset < 0) return null;
            }

            return data;
        }

        /// <summary>Byte size of a fixed-size tag, or -1 for variable-length / unsupported tags.</summary>
        private static int GetFixedSize(int tag)
        {
            switch (tag)
            {
                case ArgBool:
                case ArgByte:
                    return 1;
                case ArgSByte:
                case ArgShort:
                case ArgUShort:
                    return 2;
                case ArgInt:
                case ArgUInt:
                case ArgFloat:
                    return 4;
                case ArgLong:
                case ArgULong:
                case ArgDouble:
                case ArgVector2:
                    return 8;
                case ArgVector3:
                    return 12;
                case ArgVector4:
                case ArgQuaternion:
                case ArgColor:
                    return 16;
                default:
                    return -1;
            }
        }

        /// <summary>Text form of a variable-length value; null for a null value or on failure.</summary>
        [CanBeNull]
        private static string ToText([CanBeNull] object value, int tag)
        {
            if (value == null) return null;
            if (tag == ArgString) return (string)value;
            if (tag != ArgDataList && tag != ArgDataDictionary) return null;

            DataToken token;
            if (tag == ArgDataList) token = (DataList)value;
            else token = (DataDictionary)value;

            if (!VRCJson.TrySerializeToJson(token, JsonExportType.Minify, out var json))
            {
                Debug.LogError($"[<color=cyan>ReplicatedEventCodec</color>] Failed to serialize argument: {json}");
                return null;
            }

            return json.String;
        }

        /// <summary>Writes one value and returns the offset after it, or -1 on failure.</summary>
        private static int WriteValue(byte[] data, int offset, int tag, [CanBeNull] object value, [CanBeNull] byte[] blob)
        {
            switch (tag)
            {
                case ArgBool:
                    data[offset] = (bool)value ? (byte)1 : (byte)0;
                    return offset + 1;
                case ArgByte:
                    data[offset] = (byte)value;
                    return offset + 1;
                case ArgSByte:
                {
                    short widened = (sbyte)value;
                    return Write(data, offset, BitConverter.GetBytes(widened));
                }
                case ArgShort:
                    return Write(data, offset, BitConverter.GetBytes((short)value));
                case ArgUShort:
                    return Write(data, offset, BitConverter.GetBytes((ushort)value));
                case ArgInt:
                    return Write(data, offset, BitConverter.GetBytes((int)value));
                case ArgUInt:
                    return Write(data, offset, BitConverter.GetBytes((uint)value));
                case ArgLong:
                    return Write(data, offset, BitConverter.GetBytes((long)value));
                case ArgULong:
                    return Write(data, offset, BitConverter.GetBytes((ulong)value));
                case ArgFloat:
                    return Write(data, offset, BitConverter.GetBytes((float)value));
                case ArgDouble:
                    return Write(data, offset, BitConverter.GetBytes((double)value));
                case ArgVector2:
                {
                    var v = (Vector2)value;
                    offset = WriteFloat(data, offset, v.x);
                    return WriteFloat(data, offset, v.y);
                }
                case ArgVector3:
                {
                    var v = (Vector3)value;
                    offset = WriteFloat(data, offset, v.x);
                    offset = WriteFloat(data, offset, v.y);
                    return WriteFloat(data, offset, v.z);
                }
                case ArgVector4:
                {
                    var v = (Vector4)value;
                    return WriteFloat4(data, offset, v.x, v.y, v.z, v.w);
                }
                case ArgQuaternion:
                {
                    var v = (Quaternion)value;
                    return WriteFloat4(data, offset, v.x, v.y, v.z, v.w);
                }
                case ArgColor:
                {
                    var v = (Color)value;
                    return WriteFloat4(data, offset, v.r, v.g, v.b, v.a);
                }
                case ArgString:
                case ArgDataList:
                case ArgDataDictionary:
                case ArgByteArray:
                    if (blob == null) return Write(data, offset, BitConverter.GetBytes(-1));
                    offset = Write(data, offset, BitConverter.GetBytes(blob.Length));
                    return Write(data, offset, blob);
                default:
                    return -1;
            }
        }

        private static int Write(byte[] data, int offset, byte[] bytes)
        {
            Array.Copy(bytes, 0, data, offset, bytes.Length);
            return offset + bytes.Length;
        }

        private static int WriteFloat(byte[] data, int offset, float value)
        {
            return Write(data, offset, BitConverter.GetBytes(value));
        }

        private static int WriteFloat4(byte[] data, int offset, float a, float b, float c, float d)
        {
            offset = WriteFloat(data, offset, a);
            offset = WriteFloat(data, offset, b);
            offset = WriteFloat(data, offset, c);
            return WriteFloat(data, offset, d);
        }

        #endregion

        #region Decode

        /// <summary>
        /// Decodes <paramref name="count"/> values typed by <c>tags[tagStart ..]</c>.
        /// Returns null if <paramref name="data"/> is malformed, truncated or has trailing bytes.
        /// </summary>
        [PublicAPI] [CanBeNull]
        public static object[] Decode([CanBeNull] byte[] data, int[] tags, int tagStart, int count)
        {
            if (data == null) data = new byte[0];

            var result = new object[count];
            var offset = 0;
            for (var i = 0; i < count; i++)
            {
                var tag = tags[tagStart + i];
                var fixedSize = GetFixedSize(tag);
                if (fixedSize >= 0)
                {
                    if (offset + fixedSize > data.Length) return null;
                    result[i] = ReadFixed(data, offset, tag);
                    offset += fixedSize;
                    continue;
                }

                if (!IsNullableTag(tag) || offset + 4 > data.Length) return null;
                var length = BitConverter.ToInt32(data, offset);
                offset += 4;
                if (length == -1) continue; // null
                if (length < 0 || offset + length > data.Length) return null;

                if (tag == ArgByteArray)
                {
                    var bytes = new byte[length];
                    Array.Copy(data, offset, bytes, 0, length);
                    offset += length;
                    result[i] = bytes;
                    continue;
                }

                var text = Encoding.UTF8.GetString(data, offset, length);
                offset += length;

                if (tag == ArgString)
                {
                    result[i] = text;
                    continue;
                }

                if (!VRCJson.TryDeserializeFromJson(text, out var token)) return null;
                if (tag == ArgDataList)
                {
                    if (token.TokenType != TokenType.DataList) return null;
                    result[i] = token.DataList;
                }
                else
                {
                    if (token.TokenType != TokenType.DataDictionary) return null;
                    result[i] = token.DataDictionary;
                }
            }

            return offset == data.Length ? result : null;
        }

        /// <summary>Reads a fixed-size value. The caller has checked the bounds.</summary>
        // Each case assigns a typed local before boxing: UdonSharp drops a numeric cast that is boxed directly.
        private static object ReadFixed(byte[] data, int offset, int tag)
        {
            switch (tag)
            {
                case ArgBool:
                {
                    bool v = data[offset] != 0;
                    return v;
                }
                case ArgByte:
                {
                    byte v = data[offset];
                    return v;
                }
                case ArgSByte:
                {
                    var widened = BitConverter.ToInt16(data, offset);
                    if (widened < sbyte.MinValue || widened > sbyte.MaxValue) widened = 0;
                    sbyte v = (sbyte)widened;
                    return v;
                }
                case ArgShort:
                {
                    short v = BitConverter.ToInt16(data, offset);
                    return v;
                }
                case ArgUShort:
                {
                    ushort v = BitConverter.ToUInt16(data, offset);
                    return v;
                }
                case ArgInt:
                {
                    int v = BitConverter.ToInt32(data, offset);
                    return v;
                }
                case ArgUInt:
                {
                    uint v = BitConverter.ToUInt32(data, offset);
                    return v;
                }
                case ArgLong:
                {
                    long v = BitConverter.ToInt64(data, offset);
                    return v;
                }
                case ArgULong:
                {
                    ulong v = BitConverter.ToUInt64(data, offset);
                    return v;
                }
                case ArgFloat:
                {
                    float v = BitConverter.ToSingle(data, offset);
                    return v;
                }
                case ArgDouble:
                {
                    double v = BitConverter.ToDouble(data, offset);
                    return v;
                }
                case ArgVector2:
                {
                    var v = new Vector2(ReadFloat(data, offset), ReadFloat(data, offset + 4));
                    return v;
                }
                case ArgVector3:
                {
                    var v = new Vector3(ReadFloat(data, offset), ReadFloat(data, offset + 4), ReadFloat(data, offset + 8));
                    return v;
                }
                case ArgVector4:
                {
                    var v = new Vector4(ReadFloat(data, offset), ReadFloat(data, offset + 4),
                        ReadFloat(data, offset + 8), ReadFloat(data, offset + 12));
                    return v;
                }
                case ArgQuaternion:
                {
                    var v = new Quaternion(ReadFloat(data, offset), ReadFloat(data, offset + 4),
                        ReadFloat(data, offset + 8), ReadFloat(data, offset + 12));
                    return v;
                }
                case ArgColor:
                {
                    var v = new Color(ReadFloat(data, offset), ReadFloat(data, offset + 4),
                        ReadFloat(data, offset + 8), ReadFloat(data, offset + 12));
                    return v;
                }
                default:
                    return null;
            }
        }

        private static float ReadFloat(byte[] data, int offset)
        {
            return BitConverter.ToSingle(data, offset);
        }

        #endregion
    }
}
