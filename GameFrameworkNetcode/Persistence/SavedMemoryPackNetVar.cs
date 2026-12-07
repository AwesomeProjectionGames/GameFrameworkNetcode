#nullable enable

using System;
using System.Collections.Generic;
using GameFramework.Persistence;
using MemoryPack;
using Unity.Netcode;

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    /// <summary>
    /// Generic <see cref="NetworkVariableBase"/> serialized with MemoryPack both over the network and on disk,
    /// exposing the same unified reactive lifecycle (<see cref="OnAnyChange"/> / <see cref="Bind(Action{T}, bool)"/>)
    /// as <see cref="SavedNetworkVariable{T}"/>.
    /// Use for arbitrary <c>[MemoryPackable]</c> classes, lists, or structs containing strings that NGO's
    /// unmanaged <see cref="NetworkVariable{T}"/> cannot carry natively.
    /// Must be instantiated as a field initializer so NGO discovers it during <c>InitializeVariables()</c>.
    /// </summary>
    public class SavedMemoryPackNetVar<T> : NetworkVariableBase, IPersistentField
    {
        public string SaveKey { get; }
        public int RestoreOrder { get; }

        /// <summary>True while <see cref="Value"/> is being replaced by <see cref="RestoreBytes"/>.</summary>
        protected bool IsRestoring { get; private set; }

        public event Action<T, T>? OnValueChanged;

        /// <summary>
        /// Unified change notification covering local initialization, initial network sync / late-join,
        /// live gameplay updates, and snapshot restoration (including unchanged restored values).
        /// </summary>
        public event Action<T, NetVarChangeSource>? OnAnyChange
        {
            add => _notifier.OnAnyChange += value;
            remove => _notifier.OnAnyChange -= value;
        }

        private readonly Func<T> _defaultFactory;
        private T _value;
        private NetVarChangeNotifier<T> _notifier;
        private bool _pendingRestoreDelta;

        public T Value
        {
            get => _value;
            set
            {
                if (EqualityComparer<T>.Default.Equals(_value, value)) return;
                T prev = _value;
                _value = value;
                SetDirty(true);
                OnValueChanged?.Invoke(prev, _value);
                if (!IsRestoring)
                {
                    _pendingRestoreDelta = false;
                    _notifier.Notify(_value, NetVarChangeSource.Live, force: true);
                }
            }
        }

        public SavedMemoryPackNetVar(
            string saveKey,
            Func<T>? defaultFactory = null,
            NetworkVariableReadPermission readPerm = NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission writePerm = NetworkVariableWritePermission.Server,
            int restoreOrder = 0)
            : base(readPerm, writePerm)
        {
            SaveKey = saveKey;
            RestoreOrder = restoreOrder;
            // Use a factory rather than a shared default instance so reference types (e.g. List<T>) are never aliased across resets.
            _defaultFactory = defaultFactory ?? (() => default!);
            _value = _defaultFactory();
        }

        /// <summary>
        /// Subscribes to <see cref="OnAnyChange"/> without inspecting the <see cref="NetVarChangeSource"/>.
        /// When <paramref name="invokeImmediately"/> is true, invokes <paramref name="handler"/> right away with the current <see cref="Value"/>.
        /// </summary>
        public void Bind(Action<T> handler, bool invokeImmediately = true)
            => Bind((val, _) => handler(val), invokeImmediately);

        /// <summary>
        /// Subscribes to <see cref="OnAnyChange"/>.
        /// When <paramref name="invokeImmediately"/> is true, invokes <paramref name="handler"/> right away with <see cref="NetVarChangeSource.LocalInit"/>.
        /// </summary>
        public void Bind(Action<T, NetVarChangeSource> handler, bool invokeImmediately = true)
            => _notifier.Bind(handler, _value, invokeImmediately);

        /// <summary>
        /// Unsubscribes a handler previously registered with <see cref="Bind(Action{T, NetVarChangeSource}, bool)"/>.
        /// </summary>
        public void Unbind(Action<T, NetVarChangeSource> handler) => _notifier.Unbind(handler);

        /// <summary>
        /// Mutates a reference-type payload (class/list) in place and marks the NetworkVariable dirty for replication.
        /// Prevents the classic silent-mutation pitfall where modifying a reference bypasses <see cref="Value"/>'s equality check.
        /// </summary>
        public void Modify(Action<T> mutator)
        {
            mutator(_value);
            MarkDirty();
        }

        /// <summary>Forces NGO to replicate the current value and notifies local listeners.</summary>
        public void MarkDirty()
        {
            SetDirty(true);
            OnValueChanged?.Invoke(_value, _value);
            if (!IsRestoring)
            {
                _pendingRestoreDelta = false;
                _notifier.Notify(_value, NetVarChangeSource.Live, force: true);
            }
        }

        public override void OnInitialize()
        {
            base.OnInitialize();
            _notifier.Notify(_value, NetVarChangeSource.NetworkSync, force: false);
        }

        public override void WriteField(FastBufferWriter writer)
        {
            byte[] bytes = MemoryPackSerializer.Serialize(_value);
            writer.WriteValueSafe(bytes.Length);
            if (bytes.Length > 0) writer.WriteBytesSafe(bytes, bytes.Length);
        }

        public override void ReadField(FastBufferReader reader)
        {
            T prev = _value;
            _value = ReadPayload(reader);
            OnValueChanged?.Invoke(prev, _value);
            _notifier.Notify(_value, NetVarChangeSource.NetworkSync, force: false);
        }

        // Full-snapshot replication: MemoryPack payloads are compact and not diff-encoded per field.
        public override void WriteDelta(FastBufferWriter writer)
        {
            writer.WriteValueSafe(_pendingRestoreDelta);
            WriteField(writer);
        }

        public override void ReadDelta(FastBufferReader reader, bool keepDirtyDelta)
        {
            reader.ReadValueSafe(out bool isRestore);
            T prev = _value;
            _value = ReadPayload(reader);
            if (isRestore)
            {
                IsRestoring = true;
                try
                {
                    OnValueChanged?.Invoke(prev, _value);
                }
                finally
                {
                    IsRestoring = false;
                }

                _notifier.Notify(_value, NetVarChangeSource.Restore, force: true);
            }
            else
            {
                OnValueChanged?.Invoke(prev, _value);
                _notifier.Notify(_value, NetVarChangeSource.Live, force: true);
            }
        }

        public override void ResetDirty()
        {
            base.ResetDirty();
            _pendingRestoreDelta = false;
        }

        public byte[] CaptureBytes() => MemoryPackSerializer.Serialize(_value);

        public void RestoreBytes(byte[] data)
        {
            T restored = data is { Length: > 0 }
                ? MemoryPackSerializer.Deserialize<T>(data)!
                : _defaultFactory();

            IsRestoring = true;
            _pendingRestoreDelta = true;
            try
            {
                T prev = _value;
                _value = restored;
                SetDirty(true);
                OnValueChanged?.Invoke(prev, _value);
            }
            finally
            {
                IsRestoring = false;
            }

            _notifier.Notify(restored, NetVarChangeSource.Restore, force: true);
        }

        private T ReadPayload(FastBufferReader reader)
        {
            reader.ReadValueSafe(out int length);
            if (length > 0)
            {
                byte[] bytes = new byte[length];
                reader.ReadBytesSafe(ref bytes, length);
                return MemoryPackSerializer.Deserialize<T>(bytes)!;
            }

            return _defaultFactory();
        }
    }
}
