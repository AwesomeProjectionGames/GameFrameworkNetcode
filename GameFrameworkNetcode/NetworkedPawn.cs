#nullable enable

using System;
using AwesomeProjectionCoreUtils.Extensions;
using GameFramework;
using Unity.Netcode;
using Unity.Netcode.Components;
using UnityEngine;
using UnityGameFrameworkImplementations.BaseImplementation;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    /// <summary>
    /// The netcode implementation of a pawn.
    /// Keeps <see cref="NetworkTransform"/> owner-authoritative: if the server invokes <see cref="Teleport"/>
    /// on a pawn owned by a remote client, the teleport is forwarded to the owner via RPC so the owner
    /// commits it locally without fighting transform authority.
    /// </summary>
    public abstract class NetworkedPawn : NetworkedActor, IPawn
    {
        #region Pawn
        [ReplicatedMethod]
        public void Respawn()
        {
            if (!this.GameMode().IsAlive())
            {
                Debug.LogError("GameMode is not set. Cannot respawn player.");
                return;
            }

            Tuple<Vector3, Quaternion> tuple = this.GameMode()!.GetSpawnPoint(this).Select();
            if (tuple == null)
            {
                Debug.LogError("No spawn point found for player " + gameObject.name);
                return;
            }
            Teleport(tuple.Item1, tuple.Item2);
        }

        /// <summary>
        /// Teleports this pawn to <paramref name="location"/> and <paramref name="rotation"/>.
        /// When called on the server for a pawn owned by a remote client, instructs the owning client
        /// to perform the teleport locally so owner-authoritative <see cref="NetworkTransform"/> stays authoritative.
        /// </summary>
        [ReplicatedMethod]
        public virtual void Teleport(Vector3 location, Quaternion rotation)
        {
            if (IsSpawned && IsServer && !IsOwner)
            {
                TeleportOwnerRpc(location, rotation, RpcTarget.Single(OwnerClientId, RpcTargetUse.Temp));
                return;
            }

            ApplyLocalTeleport(location, rotation);
        }

        [Rpc(SendTo.SpecifiedInParams)]
        private void TeleportOwnerRpc(Vector3 location, Quaternion rotation, RpcParams rpcParams = default)
        {
            ApplyLocalTeleport(location, rotation);
        }

        /// <summary>
        /// Applies the teleport locally on the authoritative transform owner (and commits to
        /// <see cref="NetworkTransform"/> when present and writable). Override in physics pawns
        /// to update the Rigidbody pose cleanly.
        /// </summary>
        protected virtual void ApplyLocalTeleport(Vector3 location, Quaternion rotation)
        {
            transform.position = location;
            transform.rotation = rotation;
            CommitNetworkTransformTeleport(location, rotation);
        }

        protected void CommitNetworkTransformTeleport(Vector3 location, Quaternion rotation)
        {
            if (TryGetComponent(out NetworkTransform netTransform) && netTransform.IsSpawned && netTransform.CanCommitToTransform)
            {
                netTransform.Teleport(location, rotation, transform.localScale);
            }
        }
        #endregion
    }
}