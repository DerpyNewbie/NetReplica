using System;

namespace DerpyNewbie.NetReplica
{
    /// <summary>
    /// Marks a public method of a <see cref="ReplicatedBehaviour"/> as callable through
    /// <see cref="ReplicatedBehaviour.SendReplicatedEvent(ReplicaEventTarget,string)"/>.
    /// Unmarked methods can't be called by other players.
    /// </summary>
    /// <remarks>
    /// The method may take up to 8 parameters of these types: bool, sbyte, byte, short, ushort, int, uint, long,
    /// ulong, float, double, string, Vector2, Vector3, Vector4, Quaternion, Color, DataList, DataDictionary, byte[].
    /// It must not be overloaded, static, or use ref/out parameters.
    /// </remarks>
    [AttributeUsage(AttributeTargets.Method, Inherited = true)]
    public class ReplicatedEventAttribute : Attribute
    {
    }
}
