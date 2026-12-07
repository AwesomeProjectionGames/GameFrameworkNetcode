#nullable enable

using System;
using AwesomeProjectionCoreUtils.Extensions;
using GameFramework;
using GameFramework.Identification;
using GameFramework.Persistence;
using MemoryPack;
using Unity.Netcode;

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    /// <summary>
    /// <see cref="SavedNetworkVariable{NetworkObjectReference}"/> that persists cross-actor references using the
    /// target actor's stable <see cref="IHaveUUID.UUID"/> (since NGO <c>NetworkObjectId</c>s are ephemeral per session).
    /// Restores in two passes: Pass 1 clears local state and stashes the UUID; Pass 2 resolves the actor
    /// once every entity in the world has been spawned and had its UUID restored.
    /// </summary>
    public class SavedActorRefNetVar : SavedNetworkVariable<NetworkObjectReference>, IPersistentFieldLinker
    {
        /// <summary>
        /// Invoked in Pass 1 before resolution (or when the saved reference is empty) so the owning component
        /// can release any stale runtime state (e.g. unfreezing a previously socketed item on a scene actor).
        /// </summary>
        public event Action? OnCleared;

        /// <summary>
        /// Invoked in Pass 2 immediately before writing <see cref="NetworkVariable{T}.Value"/>, allowing the component to prepare
        /// ownership or claim flags (e.g. <c>SetOwner</c>, <c>_serverClaimed = true</c>) before NGO replicates the reference.
        /// </summary>
        public event Action<IActor>? OnBeforeLinkAssign;

        private string? _pendingUuid;

        public SavedActorRefNetVar(
            string saveKey,
            NetworkVariableReadPermission readPerm = NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission writePerm = NetworkVariableWritePermission.Server,
            int restoreOrder = 0)
            : base(saveKey, default, readPerm, writePerm, restoreOrder)
        {
        }

        public override byte[] CaptureBytes()
        {
            if (Value.Equals(default)) return Array.Empty<byte>();
            IActor? actor = Value.GetActorFromNetworkObject();
            return actor != null && actor.IsAlive() && !string.IsNullOrEmpty(actor.UUID)
                ? MemoryPackSerializer.Serialize(actor.UUID)
                : Array.Empty<byte>();
        }

        public override void RestoreBytes(byte[] data)
        {
            _pendingUuid = null;
            OnCleared?.Invoke();

            // Defer resolution to Pass 2 because the target actor may not have its saved UUID applied yet.
            if (data is { Length: > 0 })
            {
                string? uuid = MemoryPackSerializer.Deserialize<string>(data);
                if (!string.IsNullOrEmpty(uuid))
                {
                    _pendingUuid = uuid;
                    return;
                }
            }

            AssignRestoredValue(default);
        }

        public void ResolveReferences(IIDRegistry registry)
        {
            if (string.IsNullOrEmpty(_pendingUuid)) return;

            string uuid = _pendingUuid!;
            _pendingUuid = null;

            IActor? actor = registry.GetByID<IActor>(uuid);
            NetworkObject? netObj = actor != null && actor.IsAlive() ? actor.GetNetworkObject() : null;

            if (actor != null && netObj != null && netObj.IsSpawned)
            {
                OnBeforeLinkAssign?.Invoke(actor);
                AssignRestoredValue(netObj);
            }
            else
            {
                // Target actor is absent or offline: clear the stale reference and notify the component.
                AssignRestoredValue(default);
            }
        }
    }
}
