#nullable enable

using System;
using MemoryPack;
using Unity.Collections;
using UnityEngine;

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    /// <summary>
    /// Registers custom MemoryPack formatters for Unity.Collections <c>FixedString*Bytes</c> types
    /// so <see cref="SavedNetworkVariable{T}"/> can serialize NGO-friendly fixed strings directly.
    /// </summary>
    public static class MemoryPackNetcodeFormatters
    {
        // SubsystemRegistration runs before scene load and on every Play Mode entry even with Domain Reload disabled.
        [RuntimeInitializeOnLoadMethod(RuntimeInitializeLoadType.SubsystemRegistration)]
        private static void Register()
        {
            RegisterStringAdapter(v => v.ToString(), s => new FixedString32Bytes(s));
            RegisterStringAdapter(v => v.ToString(), s => new FixedString64Bytes(s));
            RegisterStringAdapter(v => v.ToString(), s => new FixedString128Bytes(s));
        }

        private static void RegisterStringAdapter<T>(Func<T, string> toString, Func<string, T> fromString)
        {
            if (!MemoryPackFormatterProvider.IsRegistered<T>())
            {
                MemoryPackFormatterProvider.Register(new StringAdapterFormatter<T>(toString, fromString));
            }
        }

        private sealed class StringAdapterFormatter<T> : MemoryPackFormatter<T>
        {
            private readonly Func<T, string> _toString;
            private readonly Func<string, T> _fromString;

            public StringAdapterFormatter(Func<T, string> toString, Func<string, T> fromString)
            {
                _toString = toString;
                _fromString = fromString;
            }

            public override void Serialize<TBufferWriter>(ref MemoryPackWriter<TBufferWriter> writer, ref T? value)
                => writer.WriteString(value != null ? _toString(value) : string.Empty);

            public override void Deserialize(ref MemoryPackReader reader, ref T? value)
                => value = _fromString(reader.ReadString() ?? string.Empty);
        }
    }
}
