#nullable enable

using Unity.Netcode;
using UnityEngine;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    /// <summary>
    /// Spawns a registered <see cref="NetworkObject"/> prefab on the server when the parent
    /// <see cref="NetworkObject"/> spawns, and parents it under this transform.
    /// Avoids NGO's restriction against nested <see cref="NetworkObject"/>s in runtime-spawned prefabs.
    /// </summary>
    public class NetworkedChildSpawner : NetworkBehaviour
    {
        [Tooltip("Registered NetworkPrefab to spawn as a child at runtime.")]
        [SerializeField] private GameObject? childPrefab;

        [Tooltip("If true, the spawned child is destroyed when the scene/parent is destroyed.")]
        [SerializeField] private bool destroyWithParent = true;

        private NetworkObject? _spawnedChild;

        public NetworkObject? SpawnedChild => _spawnedChild;
        public GameObject? ChildPrefab
        {
            get => childPrefab;
            set => childPrefab = value;
        }

        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();

            if (!IsServer) return;
            if (childPrefab == null)
            {
                Debug.LogWarning($"[{nameof(NetworkedChildSpawner)}] No childPrefab assigned on '{name}'.", this);
                return;
            }

            GameObject instance = Instantiate(childPrefab, transform.position, transform.rotation);
            if (instance.TryGetComponent<AbstractActor>(out var a)) a.SetPersistent(false);
            if (!instance.TryGetComponent(out NetworkObject childNetObj))
            {
                Debug.LogError($"[{nameof(NetworkedChildSpawner)}] '{childPrefab.name}' has no NetworkObject component.", this);
                Destroy(instance);
                return;
            }

            // Always pass destroyWithScene: false when destroyWithParent is true so OnNetworkDespawn
            // is the single owner of child despawning (avoids double-despawn in NetworkSceneManager.LoadScene).
            childNetObj.Spawn(destroyWithScene: false);

            if (NetworkObject != null && NetworkObject.IsSpawned)
            {
                childNetObj.TrySetParent(NetworkObject, worldPositionStays: true);
            }

            _spawnedChild = childNetObj;
            OnChildSpawned(instance);
        }

        public override void OnNetworkDespawn()
        {
            if (IsServer && _spawnedChild != null && _spawnedChild.IsSpawned)
            {
                _spawnedChild.Despawn(true);
            }
            _spawnedChild = null;
            base.OnNetworkDespawn();
        }

        /// <summary>
        /// Called on the server right after the child <see cref="NetworkObject"/> is spawned and parented.
        /// Override to configure the spawned child.
        /// </summary>
        protected virtual void OnChildSpawned(GameObject childInstance) { }
    }
}
