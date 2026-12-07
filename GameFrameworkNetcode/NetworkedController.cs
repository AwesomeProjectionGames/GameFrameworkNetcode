#nullable enable
using System;
using AwesomeProjectionCoreUtils.Extensions;
using GameFramework;
using Unity.Collections;
using Unity.Netcode;
using UnityEngine;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    public abstract class NetworkedController : NetworkedActor, IController
    {
        public abstract IMachine Machine { get; }
        public abstract string Name { get; }
        public IActor? ControlledActor { get; set; }
        public ISpectateController? SpectateController { get; set; }

        /// <summary>
        /// Stable persistent player identifier (independent of ephemeral NGO ClientId), used as key in savegames.
        /// Server-authoritative.
        /// </summary>
        public string PlayerKey { get; private set; } = string.Empty;

        private IPawn? _primaryBody;

        /// <inheritdoc />
        public IPawn? PrimaryBody => _primaryBody.IsAlive() ? _primaryBody : null;

        /// <inheritdoc />
        public void SetPlayerKey(string playerKey)
        {
            if (!IsServer || string.IsNullOrEmpty(playerKey)) return;
            PlayerKey = playerKey;
        }

        /// <inheritdoc />
        public void SetPrimaryBody(IPawn? body)
        {
            if (!IsServer) return;
            _primaryBody = body;
        }

        // Initializing with default (null) value
        private readonly NetworkVariable<NetworkObjectReference> _netControlledActorReference = new(
            default,
            NetworkVariableReadPermission.Everyone,
            NetworkVariableWritePermission.Server
        );

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();

            // Subscribe to changes
            _netControlledActorReference.OnValueChanged += HandleControlledActorChanged;

            // This is usefull only if it's an other client joining the game mid-session (and the ownerReference is already set but didn't trigger the event)
            if (!_netControlledActorReference.Value.Equals(default))
            {
                // Initial sync: If we are joining late or just spawned, process the current value
                HandleControlledActorChanged(default, _netControlledActorReference.Value);
            }
        }

        public override void OnNetworkDespawn()
        {
            _netControlledActorReference.OnValueChanged -= HandleControlledActorChanged;
            base.OnNetworkDespawn();
        }

        // -------------------------------------------------------------------------
        // Public API
        // -------------------------------------------------------------------------

        [ReplicatedMethod]
        public void PossessActor(IActor actor)
        {
            // 1. Validation
            if (actor == null || (actor is UnityEngine.Object obj && obj == null))
            {
                Debug.LogError("Attempted to possess a null actor.", this);
                return;
            }

            // check if actor is compatible with Netcode
            if (actor is not NetworkBehaviour networkBehaviour)
            {
                Debug.LogError($"Attempted to possess an actor that is not a NetworkBehaviour. Actor: {actor}. Operation aborted.", this);
                return;
            }

            // 2. Permission Check
            if (!IsServer && !IsOwner)
            {
                Debug.LogError("Only the Server or the Owner can initiate possession. Operation aborted.", this);
                return;
            }

            // 3. Apply synchronously on server or request via RPC from owner client
            if (IsServer)
            {
                _netControlledActorReference.Value = networkBehaviour.NetworkObject;
                return;
            }
            RequestPossessActorRpc(networkBehaviour.NetworkObject);
        }

        [ReplicatedMethod]
        public void UnpossessActor()
        {
            // 1. Validation
            if (!ControlledActor.IsAlive())
            {
                Debug.LogError("Attempted to unpossess when there is no currently possessed actor. Operation aborted.", this);
                return;
            }

            // 2. Permission Check
            if (!IsServer && !IsOwner)
            {
                Debug.LogError("Only the Server or the Owner can initiate unpossession. Operation aborted.", this);
                return;
            }

            // 3. Apply synchronously on server or request via RPC from owner client
            if (IsServer)
            {
                _netControlledActorReference.Value = default;
                return;
            }
            RequestUnpossessActorRpc();
        }

        // -------------------------------------------------------------------------
        // Server Logic.
        // -------------------------------------------------------------------------

#if UNITY_6000_0_OR_NEWER || UNITY_2023_1_OR_NEWER
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]// Everyone because we check permissions manually/allow server calls
        private void RequestPossessActorRpc(NetworkObjectReference actorRef, RpcParams serverRpcParams = default)
#else
        [ServerRpc(RequireOwnership = false)]
        private void RequestPossessActorRpc(NetworkObjectReference actorRef, ServerRpcParams serverRpcParams = default)
#endif
        {
            if (!IsServer) return;

            ulong senderId = serverRpcParams.Receive.SenderClientId;
            if (senderId != OwnerClientId && senderId != NetworkManager.ServerClientId)
            {
                Debug.LogError($"[Security] Client {senderId} tried to possess an actor with Controller {OwnerClientId} that they do not own.");
                return;
            }

            _netControlledActorReference.Value = actorRef;
        }

#if UNITY_6000_0_OR_NEWER || UNITY_2023_1_OR_NEWER
        [Rpc(SendTo.Server, InvokePermission = RpcInvokePermission.Everyone)]// Everyone because we check permissions manually/allow server calls
        private void RequestUnpossessActorRpc(RpcParams serverRpcParams = default)
#else
        [ServerRpc(RequireOwnership = false)]
        private void RequestUnpossessActorRpc(ServerRpcParams serverRpcParams = default)
#endif
        {
            if (!IsServer) return;

            ulong senderId = serverRpcParams.Receive.SenderClientId;
            if (senderId != OwnerClientId && senderId != NetworkManager.ServerClientId)
            {
                Debug.LogError($"[Security] Client {senderId} tried to unpossess an actor with Controller {OwnerClientId} that they do not own.");
                return;
            }

            _netControlledActorReference.Value = new NetworkObjectReference(); // Null reference
        }

        // -------------------------------------------------------------------------
        // Reactive Logic (Runs on All Clients + Server)
        // -------------------------------------------------------------------------

        /// <summary>
        /// This is the SINGLE point of truth. All logic reacts to the NetworkVariable change.
        /// </summary>
        private void HandleControlledActorChanged(NetworkObjectReference previousValue, NetworkObjectReference newValue)
        {
            // 1. Handle Unpossess (Cleanup previous)
            // We check if we had a locally tracked actor, or try to resolve the previous ID
            if (ControlledActor != null)
            {
                // Logic cleanup (server-authoritative ownership mutation)
                if (IsServer && ControlledActor.Owner != null && ReferenceEquals(ControlledActor.Owner, this))
                {
                    ControlledActor.RemoveOwner();
                }

                // Fire virtual callback
                OnUnpossess();

                ControlledActor = null;
            }
            // Fallback: If local state was desynced, ensure we don't leave dangling references based on previousValue
            else
            {
                IActor? previousActor = previousValue.GetActorFromNetworkObject();
                if (IsServer && previousActor != null && previousActor.IsAlive() && ReferenceEquals(previousActor.Owner, this))
                {
                    previousActor.RemoveOwner();
                }
            }

            // 2. Handle Possess (Setup new)
            IActor? newActor = newValue.GetActorFromNetworkObject();

            // Check if the new value is actually a valid actor
            if (newActor != null && newActor.IsAlive())
            {
                ControlledActor = newActor;
                if (IsServer)
                {
                    newActor.SetOwner(this);
                }

                // Fire virtual callback
                OnPossess(newActor);
            }
        }

        /// <summary>
        /// Called after a actor has been successfully possessed via Network Sync.
        /// </summary>
        protected virtual void OnPossess(IActor actor)
        {
            // Custom logic override
        }

        /// <summary>
        /// Called after a actor has been unpossessed via Network Sync.
        /// </summary>
        protected virtual void OnUnpossess()
        {
            // Custom logic override
        }
    }
}