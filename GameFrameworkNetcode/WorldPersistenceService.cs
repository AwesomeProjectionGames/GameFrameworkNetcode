#nullable enable

using System;
using System.Collections;
using System.Collections.Generic;
using System.Threading.Tasks;
using AwesomeProjectionCoreUtils.Extensions;
using GameFramework;
using GameFramework.Dependencies;
using GameFramework.Events;
using GameFramework.Identification;
using GameFramework.Persistence;
using Unity.Netcode;
using UnityEngine;
using UnityEngine.SceneManagement;
using UnityGameFrameworkImplementations.BaseImplementation;
using UnityGameFrameworkImplementations.BaseImplementation.Persistence;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    /// <summary>
    /// Host-authoritative global world persistence service living on the <c>DontDestroyOnLoad</c>
    /// <see cref="GameInstance"/> GameObject so restore coroutines survive <see cref="LoadSceneMode.Single"/> reloads.
    /// Captures and restores the GameMode, scene-placed actors (including destroyed tombstones),
    /// dynamically spawned actors (via <see cref="IActor.ResourcePath"/>), and connected/pending players.
    /// </summary>
    public class WorldPersistenceService : MonoBehaviour, IWorldPersistence
    {
        [Header("Configuration")]
        [Tooltip("Compress snapshot payloads with GZip when encoding to disk/bytes.")]
        [SerializeField] private bool compressSnapshots = true;

        [Tooltip("Optional redirect table for renamed or moved actor prefab ResourcePaths.")]
        [SerializeField] private ResourcePathRedirectMap? resourcePathRedirects;

        private readonly HashSet<string> _knownSceneActorUuids = new HashSet<string>(StringComparer.Ordinal);
        private readonly Dictionary<string, PlayerSnapshot> _pendingPlayers = new Dictionary<string, PlayerSnapshot>(StringComparer.Ordinal);
        private readonly List<IController> _controllersJoinedDuringRestore = new List<IController>();

        private double _sessionStartTime;
        private double _accumulatedPlayTime;
        private bool _isSaving;
        private bool _subscribedToGlobalBus;
        private NetworkManager? _subscribedNetManager;
        private bool _subscribedToNetSceneManager;

        private bool IsServer => NetworkManager.Singleton != null && NetworkManager.Singleton.IsServer && NetworkManager.Singleton.IsListening;

        public bool CanSave => IsServer && !IsRestoring && !_isSaving;
        public bool IsRestoring { get; private set; }

        private void OnEnable()
        {
            _sessionStartTime = Time.realtimeSinceStartupAsDouble;
            SceneManager.sceneLoaded += HandleUnitySceneLoaded;
            TrySubscribeGlobalEvents();
            TrySubscribeNetworkManager();
        }

        private void Start()
        {
            TrySubscribeGlobalEvents();
            TrySubscribeNetworkManager();
            if (IsServer)
            {
                RecordInitialSceneActors();
            }
        }

        private void OnDisable()
        {
            SceneManager.sceneLoaded -= HandleUnitySceneLoaded;
            UnsubscribeNetworkManager();
            if (_subscribedToGlobalBus && GameInstance.Instance != null)
            {
                GameInstance.Instance.EventDispatcher.Unsubscribe<OnPlayerControllerCreatedEvent>(OnPlayerControllerCreated);
                GameInstance.Instance.EventDispatcher.Unsubscribe<OnPlayerDisconnectingEvent>(OnPlayerDisconnecting);
                _subscribedToGlobalBus = false;
            }
        }

        private void TrySubscribeGlobalEvents()
        {
            if (_subscribedToGlobalBus || GameInstance.Instance == null) return;
            GameInstance.Instance.EventDispatcher.Subscribe<OnPlayerControllerCreatedEvent>(OnPlayerControllerCreated);
            GameInstance.Instance.EventDispatcher.Subscribe<OnPlayerDisconnectingEvent>(OnPlayerDisconnecting);
            _subscribedToGlobalBus = true;
        }

        private void TrySubscribeNetworkManager()
        {
            NetworkManager? nm = NetworkManager.Singleton;
            if (nm == null) return;

            if (_subscribedNetManager != nm)
            {
                UnsubscribeNetworkManager();
                _subscribedNetManager = nm;
                nm.OnServerStarted += HandleServerStarted;
                nm.OnServerStopped += HandleServerStopped;
            }

            if (nm.IsServer && nm.IsListening)
            {
                TrySubscribeNetSceneManager(nm);
            }
        }

        private void TrySubscribeNetSceneManager(NetworkManager nm)
        {
            if (_subscribedToNetSceneManager || nm.SceneManager == null) return;
            nm.SceneManager.OnLoadEventCompleted += HandleNetworkSceneLoadCompleted;
            _subscribedToNetSceneManager = true;
        }

        private void UnsubscribeNetworkManager()
        {
            if (_subscribedNetManager != null)
            {
                _subscribedNetManager.OnServerStarted -= HandleServerStarted;
                _subscribedNetManager.OnServerStopped -= HandleServerStopped;
                if (_subscribedToNetSceneManager && _subscribedNetManager.SceneManager != null)
                {
                    _subscribedNetManager.SceneManager.OnLoadEventCompleted -= HandleNetworkSceneLoadCompleted;
                }
                _subscribedNetManager = null;
            }
            _subscribedToNetSceneManager = false;
        }

        private void HandleServerStarted()
        {
            if (_subscribedNetManager != null)
            {
                TrySubscribeNetSceneManager(_subscribedNetManager);
            }
            _sessionStartTime = Time.realtimeSinceStartupAsDouble;
            RecordInitialSceneActors();
        }

        private void HandleServerStopped(bool isHost)
        {
            if (_subscribedToNetSceneManager && _subscribedNetManager?.SceneManager != null)
            {
                _subscribedNetManager.SceneManager.OnLoadEventCompleted -= HandleNetworkSceneLoadCompleted;
            }
            _subscribedToNetSceneManager = false;

            _pendingPlayers.Clear();
            _knownSceneActorUuids.Clear();
            _controllersJoinedDuringRestore.Clear();
            _accumulatedPlayTime = 0;
            _sessionStartTime = Time.realtimeSinceStartupAsDouble;
        }

        private void HandleNetworkSceneLoadCompleted(string sceneName, LoadSceneMode loadSceneMode, List<ulong> clientsCompleted, List<ulong> clientsTimedOut)
        {
            if (IsServer)
            {
                RecordInitialSceneActors();
            }
        }

        private void HandleUnitySceneLoaded(Scene scene, LoadSceneMode mode)
        {
            TrySubscribeNetworkManager();
            if (mode == LoadSceneMode.Single)
            {
                _knownSceneActorUuids.Clear();
            }
            if (IsServer)
            {
                RecordInitialSceneActors();
            }
        }

        private void RecordInitialSceneActors()
        {
            if (NetworkManager.Singleton?.SpawnManager == null) return;

            foreach (NetworkObject netObj in NetworkManager.Singleton.SpawnManager.SpawnedObjectsList)
            {
                if (netObj == null || netObj.IsSceneObject != true) continue;
                if (!netObj.TryGetComponent<IPersistentActor>(out var actor) || !actor.IsPersistent) continue;
                if (actor is IController) continue;

                if (NetworkedActor.TryGetSceneUuid(netObj, out string sceneUuid))
                {
                    _knownSceneActorUuids.Add(sceneUuid);
                }
            }
        }

        private void OnPlayerControllerCreated(OnPlayerControllerCreatedEvent evt)
        {
            TrySubscribeNetworkManager();
            if (!IsServer || evt.SpawnHandled || string.IsNullOrEmpty(evt.PlayerKey)) return;

            if (IsRestoring)
            {
                evt.MarkSpawnHandled();
                _controllersJoinedDuringRestore.Add(evt.Controller);
                return;
            }

            if (_pendingPlayers.Remove(evt.PlayerKey, out PlayerSnapshot pSnap))
            {
                evt.MarkSpawnHandled();
                StartCoroutine(RestorePendingPlayerCoroutine(evt.Controller, pSnap));
            }
        }

        private void OnPlayerDisconnecting(OnPlayerDisconnectingEvent evt)
        {
            CaptureDisconnectedPlayer(evt.Controller);
        }

        /// <summary>
        /// Server-only. Captures a disconnecting player's controller and primary body into
        /// <see cref="_pendingPlayers"/> so their progress is preserved if the host saves
        /// or if the player reconnects later in the same session.
        /// </summary>
        public void CaptureDisconnectedPlayer(IController controller)
        {
            if (!IsServer || IsRestoring || !controller.IsAlive()) return;
            if (controller is not IPersistentActor controllerActor) return;

            string playerKey = GetPlayerKey(controller);
            if (string.IsNullOrEmpty(playerKey)) return;

            ActorSnapshot? bodySnap = null;
            if (controller.PrimaryBody is IPersistentActor bodyActor && bodyActor.IsAlive())
            {
                bodySnap = CaptureActor(bodyActor, isSceneObject: false);
            }

            _pendingPlayers[playerKey] = new PlayerSnapshot
            {
                PlayerKey = playerKey,
                Controller = CaptureActor(controllerActor, isSceneObject: false),
                Body = bodySnap
            };
        }

        #region Public API (IWorldPersistence)
        public byte[] CaptureWorldBytes()
        {
            if (!CanSave)
            {
                throw new InvalidOperationException("Cannot capture world: not server, or save/restore already in progress.");
            }

            return CaptureWorldBytesInternal();
        }

        private byte[] CaptureWorldBytesInternal()
        {
            WorldSnapshot snapshot = CaptureSnapshot();
            return SnapshotFile.Encode(snapshot, compressSnapshots);
        }

        public void RestoreWorldBytes(byte[] snapshotBytes)
        {
            if (!IsServer)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Only the server/host can restore a savegame.");
                return;
            }
            if (IsRestoring)
            {
                Debug.LogWarning($"[{nameof(WorldPersistenceService)}] A restore is already in progress.");
                return;
            }

            WorldSnapshot snapshot;
            try
            {
                snapshot = SnapshotFile.Decode(snapshotBytes);
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Failed to decode snapshot: {ex}");
                return;
            }

            StartCoroutine(RestoreWorldCoroutine(snapshot));
        }

        public async Task<bool> SaveToSlotAsync(string slotName)
        {
            if (!CanSave)
            {
                Debug.LogWarning($"[{nameof(WorldPersistenceService)}] Save ignored: not server or save/restore in progress.");
                return false;
            }

            _isSaving = true;
            try
            {
                byte[] encoded = CaptureWorldBytesInternal();
                await SnapshotFile.WriteSlotAsync(slotName, encoded);
                Debug.Log($"[{nameof(WorldPersistenceService)}] Saved slot '{slotName}' ({encoded.Length} bytes) to {SnapshotFile.GetSlotPath(slotName)}");
                return true;
            }
            catch (Exception ex)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Failed to save slot '{slotName}': {ex}");
                return false;
            }
            finally
            {
                _isSaving = false;
            }
        }

        public bool LoadFromSlot(string slotName)
        {
            if (!IsServer)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Only the server/host can load a savegame.");
                return false;
            }
            if (IsRestoring)
            {
                Debug.LogWarning($"[{nameof(WorldPersistenceService)}] A restore is already in progress.");
                return false;
            }

            if (!SnapshotFile.TryReadSlot(slotName, out byte[] bytes))
            {
                Debug.LogWarning($"[{nameof(WorldPersistenceService)}] Save slot '{slotName}' not found at {SnapshotFile.GetSlotPath(slotName)}");
                return false;
            }

            RestoreWorldBytes(bytes);
            return true;
        }
        #endregion

        #region Capture
        private WorldSnapshot CaptureSnapshot()
        {
            var gameMode = GameInstance.Instance?.CurrentGameMode as NetworkedGameMode;
            if (gameMode == null)
            {
                throw new InvalidOperationException("No active NetworkedGameMode found.");
            }

            (gameMode.CurrentGameState as NetworkedGameModeState)?.SyncAlreadySpawnedActors();

            double playTime = _accumulatedPlayTime + (Time.realtimeSinceStartupAsDouble - _sessionStartTime);
            var snapshot = new WorldSnapshot
            {
                Header = new SnapshotHeader
                {
                    GameVersion = Application.version,
                    SceneName = SceneManager.GetActiveScene().name,
                    SavedAtUtcTicks = DateTime.UtcNow.Ticks,
                    PlayTimeSeconds = playTime
                },
                GameModeState = EntityStateSerializer.Capture(gameMode.ComponentsContainer, gameMode)
            };

            var excludedActors = new HashSet<IActor>();
            var capturedPlayerKeys = new HashSet<string>(StringComparer.Ordinal);

            // 1. Capture connected players (Controller + PrimaryBody)
            foreach (IController controller in gameMode.CurrentGameState.Controllers)
            {
                if (!controller.IsAlive() || controller is not IPersistentActor controllerActor) continue;

                string playerKey = GetPlayerKey(controller);

                excludedActors.Add(controllerActor);
                capturedPlayerKeys.Add(playerKey);

                ActorSnapshot? bodySnap = null;
                if (controller.PrimaryBody is IPersistentActor bodyActor && bodyActor.IsAlive())
                {
                    excludedActors.Add(bodyActor);
                    bodySnap = CaptureActor(bodyActor, isSceneObject: false);
                }

                snapshot.Players.Add(new PlayerSnapshot
                {
                    PlayerKey = playerKey,
                    Controller = CaptureActor(controllerActor, isSceneObject: false),
                    Body = bodySnap
                });
            }

            // Preserve pending offline players so saving before they reconnect does not lose their progress
            foreach (var kvp in _pendingPlayers)
            {
                if (!capturedPlayerKeys.Contains(kvp.Key))
                {
                    snapshot.Players.Add(kvp.Value);
                }
            }

            // 2. Capture world actors
            var aliveSceneUuids = new HashSet<string>(StringComparer.Ordinal);
            foreach (IActor actor in gameMode.CurrentGameState.Actors)
            {
                if (!actor.IsAlive() || excludedActors.Contains(actor) || actor is IController) continue;
                if (actor is not IPersistentActor { IsPersistent: true } persistentActor) continue;

                NetworkObject? netObj = persistentActor.GetNetworkObject();
                bool isSceneObj = netObj != null && netObj.IsSceneObject == true;

                if (isSceneObj)
                {
                    if (NetworkedActor.TryGetSceneUuid(netObj, out string initialSceneUuid))
                    {
                        aliveSceneUuids.Add(initialSceneUuid);
                        _knownSceneActorUuids.Add(initialSceneUuid);
                    }
                    snapshot.Actors.Add(CaptureActor(persistentActor, isSceneObject: true));
                }
                else
                {
                    if (string.IsNullOrEmpty(persistentActor.ResourcePath))
                    {
                        Debug.LogWarning($"[{nameof(WorldPersistenceService)}] Skipping dynamic actor '{persistentActor.Transform.name}' (UUID: {persistentActor.UUID}) because ResourcePath is empty.");
                        continue;
                    }
                    snapshot.Actors.Add(CaptureActor(persistentActor, isSceneObject: false));
                }
            }

            // 3. Tombstones for destroyed scene actors
            foreach (string knownUuid in _knownSceneActorUuids)
            {
                if (!aliveSceneUuids.Contains(knownUuid))
                {
                    snapshot.DestroyedSceneActors.Add(knownUuid);
                }
            }

            return snapshot;
        }

        private static ActorSnapshot CaptureActor(IPersistentActor actor, bool isSceneObject)
        {
            Transform tr = actor.Transform;
            return new ActorSnapshot
            {
                Uuid = actor.UUID,
                ResourcePath = isSceneObject ? string.Empty : actor.ResourcePath,
                IsSceneObject = isSceneObject,
                Position = tr.position,
                Rotation = tr.rotation,
                State = EntityStateSerializer.Capture(actor.ComponentsContainer, actor)
            };
        }
        #endregion

        #region Restore
        private IEnumerator RestoreWorldCoroutine(WorldSnapshot snapshot)
        {
            IsRestoring = true;
            _controllersJoinedDuringRestore.Clear();
            GameInstance.Instance?.EventDispatcher?.Publish(new OnWorldRestoreStartedEvent());

            NetworkManager? netManager = NetworkManager.Singleton;
            if (netManager == null || !netManager.IsServer)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Restore aborted: NetworkManager is not running as server.");
                FinishRestore(succeeded: false);
                yield break;
            }

            // Always reload target scene cleanly so destroyed scene objects, physics, and transient VFX are reset.
            string targetScene = !string.IsNullOrEmpty(snapshot.Header.SceneName)
                ? snapshot.Header.SceneName
                : SceneManager.GetActiveScene().name;

            if (!string.IsNullOrEmpty(targetScene) && netManager.SceneManager != null)
            {
                bool sceneLoaded = false;
                void OnSceneLoadComplete(string sceneName, LoadSceneMode mode, List<ulong> clientsCompleted, List<ulong> clientsTimedOut)
                {
                    if (string.Equals(sceneName, targetScene, StringComparison.Ordinal))
                    {
                        sceneLoaded = true;
                    }
                }

                netManager.SceneManager.OnLoadEventCompleted += OnSceneLoadComplete;
                netManager.SceneManager.LoadScene(targetScene, LoadSceneMode.Single);
                while (!sceneLoaded)
                {
                    yield return null;
                }
                netManager.SceneManager.OnLoadEventCompleted -= OnSceneLoadComplete;
                yield return null;
            }

            var gameMode = GameInstance.Instance?.CurrentGameMode as NetworkedGameMode;
            if (gameMode == null)
            {
                Debug.LogError($"[{nameof(WorldPersistenceService)}] Restore aborted: no active NetworkedGameMode after scene load.");
                FinishRestore(succeeded: false);
                yield break;
            }

            (gameMode.CurrentGameState as NetworkedGameModeState)?.SyncAlreadySpawnedActors();

            // 1. Collect connected controllers and despawn current player bodies + dynamic persistent world actors
            var connectedControllers = new List<IController>();
            foreach (IController ctrl in new List<IController>(gameMode.CurrentGameState.Controllers))
            {
                if (!ctrl.IsAlive()) continue;

                connectedControllers.Add(ctrl);
                if (ctrl.ControlledActor.IsAlive())
                {
                    ctrl.UnpossessActor();
                }

                IPawn? oldBody = ctrl.PrimaryBody;
                if (oldBody != null && oldBody.IsAlive())
                {
                    ctrl.SetPrimaryBody(null);
                    DespawnActor(oldBody);
                }
            }

            var dynamicToDespawn = new List<NetworkObject>();
            var liveSceneActorsByInitialUuid = new Dictionary<string, IPersistentActor>(StringComparer.Ordinal);
            foreach (NetworkObject netObj in new List<NetworkObject>(netManager.SpawnManager.SpawnedObjectsList))
            {
                if (netObj == null || !netObj.IsSpawned) continue;
                if (!netObj.TryGetComponent<IPersistentActor>(out var actor)) continue;
                if (actor is IController) continue;
                if (!actor.IsPersistent) continue;

                if (netObj.IsSceneObject == true)
                {
                    if (NetworkedActor.TryGetSceneUuid(netObj, out string sceneUuid))
                    {
                        liveSceneActorsByInitialUuid[sceneUuid] = actor;
                        _knownSceneActorUuids.Add(sceneUuid);
                    }
                }
                else
                {
                    dynamicToDespawn.Add(netObj);
                }
            }

            for (int i = 0; i < dynamicToDespawn.Count; i++)
            {
                if (dynamicToDespawn[i] != null && dynamicToDespawn[i].IsSpawned)
                {
                    dynamicToDespawn[i].Despawn(destroy: true);
                }
            }

            // 2. Despawn destroyed scene actors (tombstones)
            var tombstoneSet = new HashSet<string>(snapshot.DestroyedSceneActors, StringComparer.Ordinal);
            foreach (string deadUuid in tombstoneSet)
            {
                _knownSceneActorUuids.Add(deadUuid);
                if (liveSceneActorsByInitialUuid.TryGetValue(deadUuid, out IPersistentActor deadActor))
                {
                    liveSceneActorsByInitialUuid.Remove(deadUuid);
                    NetworkObject? deadNetObj = deadActor.GetNetworkObject();
                    if (deadNetObj != null && deadNetObj.IsSpawned)
                    {
                        deadNetObj.Despawn(destroy: false);
                        deadNetObj.gameObject.SetActive(false);
                    }
                }
            }

            // 3. Match scene actors and spawn dynamic actors (restoring initial/saved UUIDs)
            var actorsToDeserialize = new List<(IPersistentActor actor, ActorSnapshot snap)>();
            var matchedSceneUuids = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < snapshot.Actors.Count; i++)
            {
                ActorSnapshot actorSnap = snapshot.Actors[i];
                if (actorSnap.IsSceneObject)
                {
                    if (liveSceneActorsByInitialUuid.TryGetValue(actorSnap.Uuid, out IPersistentActor sceneActor))
                    {
                        matchedSceneUuids.Add(actorSnap.Uuid);
                        if (!string.Equals(sceneActor.UUID, actorSnap.Uuid, StringComparison.Ordinal))
                        {
                            sceneActor.TryToChangeUUID(actorSnap.Uuid);
                        }
                        ApplyActorPose(sceneActor, actorSnap.Position, actorSnap.Rotation);
                        actorsToDeserialize.Add((sceneActor, actorSnap));
                    }
                    else
                    {
                        Debug.LogWarning($"[{nameof(WorldPersistenceService)}] Scene actor '{actorSnap.Uuid}' from snapshot not found in active scene.");
                    }
                }
                else
                {
                    IActor? spawned = gameMode.Server_SpawnFromSnapshot(actorSnap, resourcePathRedirects);
                    if (spawned is IPersistentActor spawnedActor)
                    {
                        actorsToDeserialize.Add((spawnedActor, actorSnap));
                    }
                }
            }

            // Reset UUID on any untouched scene actors whose UUID might have drifted
            foreach (var kvp in liveSceneActorsByInitialUuid)
            {
                if (!matchedSceneUuids.Contains(kvp.Key) && !string.Equals(kvp.Value.UUID, kvp.Key, StringComparison.Ordinal))
                {
                    kvp.Value.TryToChangeUUID(kvp.Key);
                }
            }

            // 4. Prepare connected players & populate pending offline players
            _pendingPlayers.Clear();
            var snapshotPlayersByKey = new Dictionary<string, PlayerSnapshot>(StringComparer.Ordinal);
            for (int i = 0; i < snapshot.Players.Count; i++)
            {
                PlayerSnapshot pSnap = snapshot.Players[i];
                if (!string.IsNullOrEmpty(pSnap.PlayerKey))
                {
                    snapshotPlayersByKey[pSnap.PlayerKey] = pSnap;
                }
            }

            var restoredPlayers = new List<(IController controller, IPawn? body, PlayerSnapshot snap, string playerKey)>();
            var matchedPlayerKeys = new HashSet<string>(StringComparer.Ordinal);

            for (int i = 0; i < connectedControllers.Count; i++)
            {
                IController ctrl = connectedControllers[i];
                if (!ctrl.IsAlive()) continue;

                string key = GetPlayerKey(ctrl);

                if (snapshotPlayersByKey.TryGetValue(key, out PlayerSnapshot pSnap))
                {
                    matchedPlayerKeys.Add(key);
                    if (!string.IsNullOrEmpty(pSnap.Controller.Uuid))
                    {
                        ctrl.TryToChangeUUID(pSnap.Controller.Uuid);
                    }

                    IPawn? body = SpawnPlayerBody(gameMode, ctrl, pSnap);
                    restoredPlayers.Add((ctrl, body, pSnap, key));
                }
                else
                {
                    // Connected player not in this save: spawn fresh default pawn
                    SpawnFreshDefaultPawn(gameMode, ctrl);
                }
            }

            foreach (var kvp in snapshotPlayersByKey)
            {
                if (!matchedPlayerKeys.Contains(kvp.Key))
                {
                    _pendingPlayers[kvp.Key] = kvp.Value;
                }
            }

            // 5. Yield one frame so Start() and InjectEntityDependencies() run on all newly spawned actors
            yield return null;

            // 6. Pass 1 — Restore state
            EntityStateSerializer.Restore(gameMode.ComponentsContainer, snapshot.GameModeState, gameMode);

            for (int i = 0; i < actorsToDeserialize.Count; i++)
            {
                var (actor, snap) = actorsToDeserialize[i];
                if (!actor.IsAlive()) continue;
                EntityStateSerializer.Restore(actor.ComponentsContainer, snap.State, actor);
            }

            for (int i = 0; i < restoredPlayers.Count; i++)
            {
                var (ctrl, body, pSnap, playerKey) = restoredPlayers[i];
                if (!ctrl.IsAlive())
                {
                    // Player disconnected during the yield frame: preserve their snapshot for reconnection
                    _pendingPlayers[playerKey] = pSnap;
                    DespawnActor(body);
                    continue;
                }

                RestorePlayerEntities(ctrl, body, pSnap);
            }

            // 7. Pass 2 — Resolve cross-entity UUID references
            IIDRegistry registry = gameMode.CurrentGameState;
            EntityStateSerializer.Link(gameMode.ComponentsContainer, registry, gameMode);

            for (int i = 0; i < actorsToDeserialize.Count; i++)
            {
                var (actor, _) = actorsToDeserialize[i];
                if (actor.IsAlive())
                {
                    EntityStateSerializer.Link(actor.ComponentsContainer, registry, actor);
                }
            }

            for (int i = 0; i < restoredPlayers.Count; i++)
            {
                var (ctrl, body, _, _) = restoredPlayers[i];
                if (!ctrl.IsAlive()) continue;
                LinkPlayerEntities(ctrl, body, registry);
            }

            _accumulatedPlayTime = snapshot.Header.PlayTimeSeconds;
            _sessionStartTime = Time.realtimeSinceStartupAsDouble;
            gameMode.CurrentGameState.FlushNotifications();

            // Process any controllers that joined while IsRestoring was true
            var queuedControllers = new List<IController>(_controllersJoinedDuringRestore);
            _controllersJoinedDuringRestore.Clear();

            FinishRestore(succeeded: true);

            for (int i = 0; i < queuedControllers.Count; i++)
            {
                IController joinedCtrl = queuedControllers[i];
                if (!joinedCtrl.IsAlive()) continue;

                string joinedKey = GetPlayerKey(joinedCtrl);
                if (_pendingPlayers.Remove(joinedKey, out PlayerSnapshot pendingSnap))
                {
                    StartCoroutine(RestorePendingPlayerCoroutine(joinedCtrl, pendingSnap));
                }
                else
                {
                    SpawnFreshDefaultPawn(gameMode, joinedCtrl);
                }
            }
        }

        private IEnumerator RestorePendingPlayerCoroutine(IController controller, PlayerSnapshot pSnap)
        {
            var gameMode = GameInstance.Instance?.CurrentGameMode as NetworkedGameMode;
            if (gameMode == null || !controller.IsAlive()) yield break;

            if (!string.IsNullOrEmpty(pSnap.Controller.Uuid))
            {
                controller.TryToChangeUUID(pSnap.Controller.Uuid);
            }

            IPawn? body = SpawnPlayerBody(gameMode, controller, pSnap);

            // Wait 1 frame for Start() / InjectEntityDependencies()
            yield return null;

            if (!controller.IsAlive())
            {
                if (!string.IsNullOrEmpty(pSnap.PlayerKey))
                {
                    _pendingPlayers[pSnap.PlayerKey] = pSnap;
                }
                DespawnActor(body);
                yield break;
            }

            RestorePlayerEntities(controller, body, pSnap);
            LinkPlayerEntities(controller, body, gameMode.CurrentGameState);
        }

        private static string GetPlayerKey(IController ctrl) =>
            !string.IsNullOrEmpty(ctrl.PlayerKey) ? ctrl.PlayerKey : ctrl.UUID;

        private static void DespawnActor(IActor? actor, bool destroy = true)
        {
            if (actor == null || !actor.IsAlive()) return;
            NetworkObject? netObj = actor.GetNetworkObject();
            if (netObj != null && netObj.IsSpawned) netObj.Despawn(destroy);
        }

        private IPawn? SpawnPlayerBody(NetworkedGameMode gameMode, IController ctrl, PlayerSnapshot? pSnap)
        {
            IPawn? body = pSnap?.Body != null
                ? gameMode.Server_SpawnFromSnapshot(pSnap.Body, resourcePathRedirects) as IPawn
                : gameMode.DefaultPawnPrefab != null
                    ? gameMode.Spawn(gameMode.DefaultPawnPrefab) as IPawn
                    : null;

            if (body.IsAlive()) ctrl.SetPrimaryBody(body);
            return body;
        }

        private void SpawnFreshDefaultPawn(NetworkedGameMode gameMode, IController ctrl)
        {
            IPawn? pawn = SpawnPlayerBody(gameMode, ctrl, pSnap: null);
            if (!pawn.IsAlive()) return;
            ctrl.PossessActor(pawn!);
            pawn!.Respawn();
        }

        private static void RestorePlayerEntities(IController ctrl, IPawn? body, PlayerSnapshot pSnap)
        {
            if (ctrl is IPersistentActor ctrlActor)
            {
                EntityStateSerializer.Restore(ctrlActor.ComponentsContainer, pSnap.Controller.State, ctrlActor);
            }

            if (body is IPersistentActor bodyActor && bodyActor.IsAlive() && pSnap.Body != null)
            {
                EntityStateSerializer.Restore(bodyActor.ComponentsContainer, pSnap.Body.State, bodyActor);
                // Possess BEFORE teleporting so ownership transfer occurs before TeleportOwnerRpc
                ctrl.PossessActor(bodyActor);
                ApplyActorPose(bodyActor, pSnap.Body.Position, pSnap.Body.Rotation);
            }
            else if (body != null && body.IsAlive())
            {
                ctrl.PossessActor(body);
                body.Respawn();
            }
        }

        private static void LinkPlayerEntities(IController ctrl, IPawn? body, IIDRegistry registry)
        {
            if (ctrl is IPersistentActor ctrlActor && ctrlActor.IsAlive())
            {
                EntityStateSerializer.Link(ctrlActor.ComponentsContainer, registry, ctrlActor);
            }
            if (body is IPersistentActor bodyActor && bodyActor.IsAlive())
            {
                EntityStateSerializer.Link(bodyActor.ComponentsContainer, registry, bodyActor);
            }
        }

        private static void ApplyActorPose(IActor actor, Vector3 position, Quaternion rotation)
        {
            if (actor is IPawn pawn)
            {
                pawn.Teleport(position, rotation);
            }
            else
            {
                //TODO: MAYBE NOT USED
                actor.Move(position, rotation);
                if (actor.Transform.TryGetComponent<Rigidbody>(out var rb) && !rb.isKinematic)
                {
                    rb.linearVelocity = Vector3.zero;
                    rb.angularVelocity = Vector3.zero;
                }
            }
        }

        private void FinishRestore(bool succeeded)
        {
            IsRestoring = false;
            GameInstance.Instance?.EventDispatcher?.Publish(new OnWorldRestoredEvent(succeeded));
        }
        #endregion
    }
}
