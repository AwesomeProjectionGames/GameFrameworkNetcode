#nullable enable

using System;
using System.Collections.Generic;
using GameFramework.Persistence;
using MemoryPack;
using Unity.Netcode;

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    internal struct NetVarChangeNotifier<T>
    {
        private bool _hasNotified;
        private T _lastNotifiedValue;

        public event Action<T, NetVarChangeSource>? OnAnyChange;

        public void Bind(Action<T, NetVarChangeSource> handler, T currentValue, bool invokeImmediately)
        {
            OnAnyChange += handler;
            if (!invokeImmediately) return;

            _hasNotified = true;
            _lastNotifiedValue = currentValue;
            handler(currentValue, NetVarChangeSource.LocalInit);
        }

        public void Unbind(Action<T, NetVarChangeSource> handler) => OnAnyChange -= handler;

        public void Notify(T value, NetVarChangeSource source, bool force)
        {
            if (!force && _hasNotified && EqualityComparer<T>.Default.Equals(_lastNotifiedValue, value))
            {
                return;
            }

            _hasNotified = true;
            _lastNotifiedValue = value;
            OnAnyChange?.Invoke(value, source);
        }
    }

    /// <summary>
    /// <see cref="NetworkVariable{T}"/> that automatically participates in world persistence via <see cref="IPersistentField"/>
    /// and exposes a unified reactive lifecycle (<see cref="OnAnyChange"/> / <see cref="Bind(Action{T}, bool)"/>).
    /// Must be instantiated as a field initializer (never in Awake/Start) so NGO's <c>NetworkBehaviour.InitializeVariables()</c>
    /// registers it for replication. Wire <see cref="Sanitize"/> and <see cref="Bind(Action{T}, bool)"/> in <c>Awake()</c>
    /// (or in <c>OnNetworkSpawn()</c> with a matching <see cref="Unbind"/> in <c>OnNetworkDespawn()</c> when the handler depends on injected dependencies).
    /// </summary>
    public class SavedNetworkVariable<T> : NetworkVariable<T>, IPersistentField
    {
        public string SaveKey { get; }
        public int RestoreOrder { get; }

        /// <summary>
        /// True while <see cref="Value"/> is being written by <see cref="RestoreBytes"/> or a remote restore delta.
        /// </summary>
        protected bool IsRestoring { get; private set; }

        /// <summary>
        /// Optional transform/clamp applied to the deserialized value before assigning <see cref="Value"/>
        /// (e.g. <c>Mathf.Clamp01</c> to guard against out-of-range values from edited or older saves).
        /// </summary>
        public Func<T, T>? Sanitize { get; set; }

        /// <summary>
        /// Unified change notification covering local initialization, initial network sync / late-join,
        /// live gameplay updates, and snapshot restoration (including unchanged restored values).
        /// </summary>
        public event Action<T, NetVarChangeSource>? OnAnyChange
        {
            add => _notifier.OnAnyChange += value;
            remove => _notifier.OnAnyChange -= value;
        }

        private readonly T _defaultValue;
        private NetVarChangeNotifier<T> _notifier;
        private bool _pendingRestoreDelta;

        public SavedNetworkVariable(
            string saveKey,
            T defaultValue = default!,
            NetworkVariableReadPermission readPerm = NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission writePerm = NetworkVariableWritePermission.Server,
            int restoreOrder = 0)
            : base(defaultValue, readPerm, writePerm)
        {
            SaveKey = saveKey;
            RestoreOrder = restoreOrder;
            _defaultValue = defaultValue;

            base.OnValueChanged += (_, next) =>
            {
                if (!IsRestoring)
                {
                    _pendingRestoreDelta = false;
                    _notifier.Notify(next, NetVarChangeSource.Live, force: true);
                }
            };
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
            => _notifier.Bind(handler, Value, invokeImmediately);

        /// <summary>
        /// Unsubscribes a handler previously registered with <see cref="Bind(Action{T, NetVarChangeSource}, bool)"/>.
        /// </summary>
        public void Unbind(Action<T, NetVarChangeSource> handler) => _notifier.Unbind(handler);

        public override void OnInitialize()
        {
            base.OnInitialize();
            _notifier.Notify(Value, NetVarChangeSource.NetworkSync, force: false);
        }

        public override void ReadField(FastBufferReader reader)
        {
            base.ReadField(reader);
            _notifier.Notify(Value, NetVarChangeSource.NetworkSync, force: false);
        }

        public override void WriteDelta(FastBufferWriter writer)
        {
            writer.WriteValueSafe(_pendingRestoreDelta);
            base.WriteDelta(writer);
        }

        public override void ReadDelta(FastBufferReader reader, bool keepDirtyDelta)
        {
            reader.ReadValueSafe(out bool isRestore);
            if (isRestore)
            {
                IsRestoring = true;
                try
                {
                    base.ReadDelta(reader, keepDirtyDelta);
                }
                finally
                {
                    IsRestoring = false;
                }

                _notifier.Notify(Value, NetVarChangeSource.Restore, force: true);
            }
            else
            {
                base.ReadDelta(reader, keepDirtyDelta);
            }
        }

        public override void ResetDirty()
        {
            base.ResetDirty();
            _pendingRestoreDelta = false;
        }

        protected void AssignRestoredValue(T restored)
        {
            if (!EqualityComparer<T>.Default.Equals(Value, restored))
            {
                // Bracket the assignment so OnValueChanged triggered synchronously by NGO is suppressed
                // in favor of the single forced Restore notification below.
                IsRestoring = true;
                _pendingRestoreDelta = true;
                try
                {
                    Value = restored;
                }
                finally
                {
                    IsRestoring = false;
                }

                if (!IsDirty())
                {
                    _pendingRestoreDelta = false;
                }
            }

            _notifier.Notify(Value, NetVarChangeSource.Restore, force: true);
        }

        public virtual byte[] CaptureBytes() => MemoryPackSerializer.Serialize(Value);

        public virtual void RestoreBytes(byte[] data)
        {
            T restored = data is { Length: > 0 }
                ? MemoryPackSerializer.Deserialize<T>(data)!
                : _defaultValue;

            if (Sanitize != null)
            {
                restored = Sanitize(restored);
            }

            AssignRestoredValue(restored);
        }
    }
}
