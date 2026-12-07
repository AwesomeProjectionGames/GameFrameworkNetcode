#nullable enable

using GameFramework;
using Unity.Netcode;
using UnityGameFrameworkImplementations.Core;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    /// <summary>
    /// Netcode game state implementation backed by the push-based <see cref="BaseGameState"/> registry.
    /// Actors register/unregister synchronously in <see cref="NetworkedActor.OnNetworkSpawn"/> and
    /// <see cref="NetworkedActor.OnNetworkDespawn"/>; change notifications are batched in <c>LateUpdate</c>.
    /// </summary>
    public class NetworkedGameModeState : BaseGameState
    {
        public override void OnNetworkSpawn()
        {
            base.OnNetworkSpawn();
            SyncAlreadySpawnedActors();
        }

        public void SyncAlreadySpawnedActors()
        {
            if (NetworkManager?.SpawnManager == null) return;

            foreach (NetworkObject netObj in NetworkManager.SpawnManager.SpawnedObjectsList)
            {
                if (netObj != null && netObj.IsSpawned && netObj.TryGetComponent<IActor>(out var actor))
                {
                    RegisterActor(actor);
                }
            }
        }
    }
}
