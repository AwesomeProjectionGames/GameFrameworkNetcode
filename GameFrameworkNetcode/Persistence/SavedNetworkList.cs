#nullable enable

using System;
using System.Collections.Generic;
using GameFramework.Identification;
using GameFramework.Persistence;
using MemoryPack;
using Unity.Netcode;
using UnityEngine;

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    /// <summary>
    /// <see cref="NetworkList{T}"/> that automatically participates in world persistence by mapping between
    /// its unmanaged NGO element type (<typeparamref name="TNet"/>) and a MemoryPack-serializable save type (<typeparamref name="TSave"/>).
    /// Supports both Pass 1 immediate restoration (<see cref="BindImmediate"/>) and Pass 2 UUID-linked restoration (<see cref="BindLinked"/>).
    /// Must be instantiated as a field initializer and bound in <c>Awake()</c>.
    /// </summary>
    public class SavedNetworkList<TNet, TSave> : NetworkList<TNet>, IPersistentField, IPersistentFieldLinker
        where TNet : unmanaged, IEquatable<TNet>
    {
        public string SaveKey { get; }
        public int RestoreOrder { get; }

        private Func<TNet, (bool include, TSave value)>? _toSave;
        private Func<TSave, (bool valid, TNet value)>? _fromSavePass1;
        private Func<TSave, IIDRegistry, (bool valid, TNet value)>? _fromSavePass2;
        private List<TSave>? _pendingPass2;

        public SavedNetworkList(
            string saveKey,
            NetworkVariableReadPermission readPerm = NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission writePerm = NetworkVariableWritePermission.Server,
            int restoreOrder = 0)
            : base(default, readPerm, writePerm)
        {
            SaveKey = saveKey;
            RestoreOrder = restoreOrder;
        }

        /// <summary>
        /// Configures Pass 1 immediate restoration for lists with no cross-actor references (e.g. completed mission IDs).
        /// </summary>
        public void BindImmediate(
            Func<TNet, (bool include, TSave value)> toSave,
            Func<TSave, (bool valid, TNet value)> fromSave)
        {
            _toSave = toSave;
            _fromSavePass1 = fromSave;
            _fromSavePass2 = null;
        }

        /// <summary>
        /// Configures Pass 2 linked restoration for lists containing <see cref="NetworkObjectReference"/> entries
        /// that must resolve target actors by UUID once all entities are spawned (e.g. stacked items on a <c>SurfaceSocket</c>).
        /// </summary>
        public void BindLinked(
            Func<TNet, (bool include, TSave value)> toSave,
            Func<TSave, IIDRegistry, (bool valid, TNet value)> fromSave)
        {
            _toSave = toSave;
            _fromSavePass1 = null;
            _fromSavePass2 = fromSave;
        }

        public byte[] CaptureBytes()
        {
            if (_toSave == null)
            {
                Debug.LogError($"[SavedNetworkList] Field '{SaveKey}' was never bound in Awake().");
                return Array.Empty<byte>();
            }

            if (Count == 0) return Array.Empty<byte>();

            var list = new List<TSave>(Count);
            for (int i = 0; i < Count; i++)
            {
                var (include, value) = _toSave(this[i]);
                if (include) list.Add(value);
            }

            return list.Count > 0 ? MemoryPackSerializer.Serialize(list) : Array.Empty<byte>();
        }

        public void RestoreBytes(byte[] data)
        {
            // Always clear first so scene actors drop any items that were not present in the savegame.
            _pendingPass2 = null;
            Clear();

            if (data is not { Length: > 0 }) return;

            var saved = MemoryPackSerializer.Deserialize<List<TSave>>(data);
            if (saved == null || saved.Count == 0) return;

            if (_fromSavePass1 != null)
            {
                for (int i = 0; i < saved.Count; i++)
                {
                    var (valid, netVal) = _fromSavePass1(saved[i]);
                    if (valid) Add(netVal);
                }
            }
            else if (_fromSavePass2 != null)
            {
                // Stash deserialized entries until Pass 2 when every referenced actor UUID is registered.
                _pendingPass2 = saved;
            }
        }

        public void ResolveReferences(IIDRegistry registry)
        {
            if (_fromSavePass2 == null || _pendingPass2 == null) return;

            List<TSave> items = _pendingPass2;
            _pendingPass2 = null;

            for (int i = 0; i < items.Count; i++)
            {
                var (valid, netVal) = _fromSavePass2(items[i], registry);
                if (valid) Add(netVal);
            }
        }
    }
}
