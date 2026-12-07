#nullable enable

using System;
using System.Collections.Generic;
using AwesomeProjectionCoreUtils.Extensions;
using GameFramework;
using GameFramework.Dependencies;
using GameFramework.Events;
using GameFramework.Identification;
using GameFramework.SpawnPoint;
using Unity.Netcode;
using UnityEngine;
using UnityGameFrameworkImplementations.BaseImplementation;
using UnityGameFrameworkImplementations.BaseImplementation.Persistence;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    [RequireComponent(typeof(NetworkedGameModeState))]
    public class NetworkedGameMode : NetEntity, IGameMode
    {
        public IPawn DefaultPawnPrefab => defaultPawnPrefab.GetComponent<IPawn>();
        public IController DefaultControllerPrefab => defaultControllerPrefab.GetComponent<IController>();
        public IGameState CurrentGameState => _networkedGameModeState;

        [SerializeField] private GameObject? defaultPawnPrefab;
        [SerializeField] GameObject defaultControllerPrefab = null!;
        [SerializeField] private BaseSpawnPoint spawnPoints;

        [BindEntityComponent] NetworkedGameModeState _networkedGameModeState;

        public override void OnNetworkSpawn()
        {
            NetworkManager.OnClientConnectedCallback += HandleClientConnected;
            NetworkManager.OnClientDisconnectCallback += HandleClientDisconnected;
        }

        public override void OnNetworkDespawn()
        {
            NetworkManager.OnClientConnectedCallback -= HandleClientConnected;
            NetworkManager.OnClientDisconnectCallback -= HandleClientDisconnected;
        }

        protected virtual void OnEnable()
        {
            if (GameInstance.Instance == null)
            {
                Debug.LogError(
                    "No GameInstance found in the scene. Make sure to have one GameInstance prefab in your scene.");
                return;
            }

            if (GameInstance.Instance.CurrentGameMode != null)
            {
                Debug.LogWarning("A game mode is already set. Replacing it with the new one.");
            }

            GameInstance.Instance.CurrentGameMode = this;

            if (!spawnPoints.IsAlive())
            {
                Debug.LogError("Spawn points are not correctly set in the MainGameMode.");
                return;
            }
        }

        protected virtual void OnDisable()
        {
            if (ReferenceEquals(GameInstance.Instance?.CurrentGameMode, this))
            {
                GameInstance.Instance.CurrentGameMode = null;
            }
        }

        protected virtual void HandleClientConnected(ulong clientId)
        {
            Server_HandleClientConnected(clientId);
        }

        protected virtual void Server_HandleClientConnected(ulong clientId)
        {
            if (!IsServer) return;
            Server_SpawnPlayer(clientId);
        }

        /// <summary>
        /// Resolves a stable machine identifier for <paramref name="clientId"/>.
        /// Override in online game modes to return a platform/account ID (Photon UserId, SteamId, UGS PlayerId).
        /// </summary>
        protected virtual string Server_ResolveMachineKey(ulong clientId)
        {
            if (NetworkManager != null && clientId == NetworkManager.ServerClientId)
            {
                return "host";
            }
            return $"client_{clientId}"; //TODO: BAD! Client ID is NOT GUARANTEED!
        }

        private string Server_ComputeNextPlayerKey(ulong clientId, IController excludeController)
        {
            string machineKey = Server_ResolveMachineKey(clientId);
            var usedKeys = new HashSet<string>(StringComparer.Ordinal);

            foreach (IController ctrl in CurrentGameState.Controllers)
            {
                if (ReferenceEquals(ctrl, excludeController) || !ctrl.IsAlive()) continue;
                if (ctrl.Machine.IsAlive() && ctrl.Machine.ClientId == clientId && !string.IsNullOrEmpty(ctrl.PlayerKey))
                {
                    usedKeys.Add(ctrl.PlayerKey);
                }
            }

            int slot = 0;
            while (usedKeys.Contains($"{machineKey}:{slot}"))
            {
                slot++;
            }
            return $"{machineKey}:{slot}";
        }

        /// <summary>
        /// Spawn a full player, including Controller and optionally spectate controller, and possess a pawn if a default pawn prefab is set.
        /// Publishes <see cref="OnPlayerControllerCreatedEvent"/> so external services (e.g. world persistence) can intercept default pawn spawning.
        /// </summary>
        protected IController? Server_SpawnPlayer(ulong clientId)
        {
            var controllerGO = Server_SpawnOwnedPawn(clientId, defaultControllerPrefab, false);
            var controller = controllerGO?.GetComponent<IController>();
            if (controller == null) return null;

            string playerKey = Server_ComputeNextPlayerKey(clientId, controller);
            controller.SetPlayerKey(playerKey);

            var evt = new OnPlayerControllerCreatedEvent(controller, playerKey);
            Entity.GlobalEventDispatcher()?.Publish(evt);

            if (!evt.SpawnHandled && defaultPawnPrefab.IsAlive())
            {
                var pawn = Spawn(defaultPawnPrefab!.GetComponent<IPawn>()) as IPawn;
                if (pawn.IsAlive())
                {
                    controller.SetPrimaryBody(pawn);
                    pawn!.Respawn();
                    controller.PossessActor(pawn!);
                }
            }
            return controller;
        }

        protected void HandleClientDisconnected(ulong clientId)
        {
            Server_HandleClientDisconnected(clientId);
        }

        protected virtual void Server_HandleClientDisconnected(ulong clientId)
        {
            if (!IsServer) return;
            var controllersSnapshot = new List<IController>(CurrentGameState.Controllers);
            for (int i = 0; i < controllersSnapshot.Count; i++)
            {
                IController ctrl = controllersSnapshot[i];
                if (!ctrl.IsAlive()) continue;
                if (ctrl.Machine.IsAlive() && ctrl.Machine.ClientId == clientId)
                {
                    Entity.GlobalEventDispatcher()?.Publish(new OnPlayerDisconnectingEvent(ctrl));
                    if (ctrl.ControlledActor.IsAlive()) ctrl.UnpossessActor();
                    IPawn? oldBody = ctrl.PrimaryBody;
                    ctrl.SetPrimaryBody(null);
                    DespawnActor(oldBody);
                }
            }
        }

        private static void DespawnActor(IActor? actor, bool destroy = true)
        {
            if (actor == null || !actor.IsAlive()) return;
            NetworkObject? netObj = actor.GetNetworkObject();
            if (netObj != null && netObj.IsSpawned) netObj.Despawn(destroy);
        }

        public ISpawnPoint GetSpawnPoint(IPawn pawn)
        {
            return spawnPoints;
        }

        #region Spawning
        [ReplicatedMethod]
        public IEntity? Spawn(IEntity prefab, bool destroyWithScene = true)
        {
            GameObject? spawned = Server_SpawnPawn(prefab.Transform.gameObject, destroyWithScene);
            if (spawned == null) return null;
            return spawned.GetComponent<IActor>();
        }

        [ReplicatedMethod]
        public IEntity? SpawnAtLocation(IEntity prefab, Vector3 location, Quaternion rotation, bool destroyWithScene = true)
        {
            IEntity? actor = Spawn(prefab, destroyWithScene);
            if (actor == null) return null;
            actor.Move(location, rotation);
            return actor;
        }

        /// <summary>
        /// Server-only. Instantiates and network-spawns an actor from a saved <see cref="ActorSnapshot"/>,
        /// resolving <see cref="ActorSnapshot.ResourcePath"/> (with optional redirects), placing it at the saved pose,
        /// and forcing its <see cref="NetworkedActor.UUID"/> back to <see cref="ActorSnapshot.Uuid"/>.
        /// </summary>
        public IActor? Server_SpawnFromSnapshot(ActorSnapshot snapshot, ResourcePathRedirectMap? redirects = null, bool destroyWithScene = true)
        {
            if (!IsServer)
            {
                Debug.LogError($"{nameof(Server_SpawnFromSnapshot)} can only be called on the server.");
                return null;
            }

            string path = redirects != null ? redirects.Resolve(snapshot.ResourcePath) : snapshot.ResourcePath;
            if (string.IsNullOrEmpty(path))
            {
                Debug.LogWarning($"[{nameof(NetworkedGameMode)}] Cannot spawn snapshot actor '{snapshot.Uuid}': empty ResourcePath.");
                return null;
            }

            GameObject? prefab = Resources.Load<GameObject>(path);
            if (prefab == null)
            {
                Debug.LogWarning($"[{nameof(NetworkedGameMode)}] Cannot spawn snapshot actor '{snapshot.Uuid}': prefab not found at Resources/'{path}'.");
                return null;
            }

            GameObject instance = Instantiate(prefab, snapshot.Position, snapshot.Rotation);
            if (instance.TryGetComponent<NetworkedActor>(out var netActor) && !string.IsNullOrEmpty(snapshot.Uuid))
            {
                netActor.Server_PrepareUuid(snapshot.Uuid);
            }

            if (instance.TryGetComponent<NetworkObject>(out var netObj))
            {
                netObj.Spawn(destroyWithScene);
            }
            else
            {
                Debug.LogWarning($"[{nameof(NetworkedGameMode)}] Snapshot prefab '{path}' has no NetworkObject.", instance);
            }

            return instance.GetComponent<IActor>();
        }

        private GameObject? Server_SpawnOwnedPawn(ulong clientId, GameObject playerPrefab, bool destroyWithScene = true)
        {
            var obj = Server_InternalSpawn(playerPrefab, destroyWithScene, out var netObj);
            netObj?.SpawnAsPlayerObject(clientId, destroyWithScene);
            return obj;
        }

        private GameObject? Server_SpawnPawn(GameObject pawnPrefab, bool destroyWithScene = true)
        {
            var obj = Server_InternalSpawn(pawnPrefab, destroyWithScene, out var netObj);
            netObj?.Spawn(destroyWithScene);
            return obj;
        }

        private GameObject? Server_InternalSpawn(GameObject prefab, bool destroyWithScene, out NetworkObject? networkObject)
        {
            networkObject = null;

            if (!IsServer)
            {
                Debug.LogError($"{nameof(Server_InternalSpawn)} can only be called on the server.");
                return null;
            }

            // If a scene instance is passed, load its project prefab asset via ResourcePath
            if (prefab.scene.IsValid())
            {
                var actor = prefab.GetComponent<IActor>();
                if (actor != null && !string.IsNullOrEmpty(actor.ResourcePath))
                {
                    var loadedAsset = Resources.Load<GameObject>(actor.ResourcePath);
                    if (loadedAsset != null)
                    {
                        prefab = loadedAsset;
                    }
                    else
                    {
                        Debug.LogError($"Cannot spawn scene instance '{prefab.name}': failed to load prefab from Resources at '{actor.ResourcePath}'.", prefab);
                        return null;
                    }
                }
                else
                {
                    Debug.LogError($"Cannot spawn scene instance '{prefab.name}': it is not an IActor or has no ResourcePath. Configure ResourcePath on the actor prefab in a Resources folder.", prefab);
                    return null;
                }
            }

            GameObject obj = Instantiate(prefab);
            networkObject = obj.GetComponent<NetworkObject>();

            if (networkObject == null)
            {
                Debug.LogWarning($"Spawned {prefab.name} but no NetworkObject was found.", prefab);
            }

            return obj;
        }
        #endregion
    }
}
