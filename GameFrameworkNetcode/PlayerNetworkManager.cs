using Unity.Netcode;

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    public class PlayerNetworkManager : NetworkManager
    {
        private void Start()
        {
            if (NetworkManager.Singleton != null && NetworkManager.Singleton != this)
            {
                Destroy(gameObject);
                return;
            }

            if (!IsListening)
            {
                StartHost();
            }
        }
    }
}