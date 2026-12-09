#nullable enable

using GameFramework;
using Unity.Netcode;
using UnityEngine;
using UnityGameFrameworkImplementations.BaseImplementation;
#if UNITY_EDITOR
using UnityEditor;
#endif

namespace UnityGameFrameworkImplementations.Core.Netcode
{
    /// <summary>
    /// Spawns a registered <see cref="NetworkObject"/> prefab on the server when the scene starts,
    /// so the spawned entity is treated as a dynamically spawned networked object (not a scene object)
    /// for persistence/save purposes.
    /// Displays a non-serialized, hierarchy-hidden visual preview of the prefab in the Unity Editor.
    /// </summary>
    [ExecuteAlways]
    public class EntitySpawner : MonoBehaviour
    {
        [Header("Spawning")]
        [Tooltip("Registered NetworkObject prefab to spawn on the server when the scene starts.")]
        [SerializeField] private GameObject? prefab;

        [Tooltip("If true, the spawned NetworkObject is destroyed when the scene is unloaded.")]
        [SerializeField] private bool destroyWithScene = true;

        [Tooltip("If true, skips spawning when WorldPersistenceService is currently restoring a savegame (prevents duplicates).")]
        [SerializeField] private bool skipWhenRestoringSave = true;

        [Header("Editor Preview")]
        [Tooltip("Show a non-serialized visual preview of the prefab in the Scene view (hidden in Hierarchy).")]
        [SerializeField] private bool showEditorPreview = true;

        private IEntity? _spawnedEntity;
        private bool _hasSpawned;
        private NetworkManager? _subscribedNetworkManager;

        /// <summary>The prefab that will be spawned on the server.</summary>
        public GameObject? Prefab
        {
            get => prefab;
            set
            {
                prefab = value;
#if UNITY_EDITOR
                SchedulePreviewRefresh();
#endif
            }
        }

        /// <summary>The <see cref="IEntity"/> spawned by this spawner, if any.</summary>
        public IEntity? SpawnedEntity => _spawnedEntity;

        private void OnEnable()
        {
#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                SchedulePreviewRefresh();
                return;
            }

            DestroyPreview();
#endif
        }

        private void Start()
        {
            if (!Application.isPlaying) return;

#if UNITY_EDITOR
            DestroyPreview();
#endif

            TrySpawnOrSubscribe();
        }

        private void OnDisable()
        {
            UnsubscribeFromNetworkManager();

#if UNITY_EDITOR
            if (!Application.isPlaying)
            {
                DestroyPreview();
            }
#endif
        }

        private void OnDestroy()
        {
            UnsubscribeFromNetworkManager();

#if UNITY_EDITOR
            DestroyPreview();
#endif
        }

        private void TrySpawnOrSubscribe()
        {
            if (_hasSpawned) return;

            NetworkManager? nm = NetworkManager.Singleton;
            if (nm == null)
            {
                Debug.LogWarning($"[{nameof(EntitySpawner)}] No NetworkManager.Singleton found when starting '{name}'.", this);
                return;
            }

            if (nm.IsListening)
            {
                if (nm.IsServer)
                {
                    SpawnNow();
                }
                return;
            }

            _subscribedNetworkManager = nm;
            nm.OnServerStarted += HandleServerStarted;
        }

        private void HandleServerStarted()
        {
            UnsubscribeFromNetworkManager();
            SpawnNow();
        }

        private void UnsubscribeFromNetworkManager()
        {
            if (_subscribedNetworkManager != null)
            {
                _subscribedNetworkManager.OnServerStarted -= HandleServerStarted;
                _subscribedNetworkManager = null;
            }
        }

        private void SpawnNow()
        {
            if (_hasSpawned) return;

            NetworkManager? nm = NetworkManager.Singleton;
            if (nm == null || !nm.IsServer || !nm.IsListening) return;

            if (skipWhenRestoringSave && IsWorldRestoring())
            {
                _hasSpawned = true;
                return;
            }

            if (prefab == null)
            {
                Debug.LogWarning($"[{nameof(EntitySpawner)}] No prefab assigned on '{name}'.", this);
                return;
            }

            if (!prefab.TryGetComponent(out IEntity entityPrefab))
            {
                Debug.LogError($"[{nameof(EntitySpawner)}] Prefab '{prefab.name}' on '{name}' has no IEntity component.", this);
                return;
            }

            IGameMode? gameMode = GameInstance.Instance != null ? GameInstance.Instance.CurrentGameMode : null;
            if (gameMode == null)
            {
                Debug.LogError($"[{nameof(EntitySpawner)}] No active GameMode found on GameInstance when spawning '{prefab.name}' from '{name}'.", this);
                return;
            }

            _spawnedEntity = gameMode.SpawnAtLocation(entityPrefab, transform.position, transform.rotation, destroyWithScene);
            if (_spawnedEntity == null)
            {
                Debug.LogWarning($"[{nameof(EntitySpawner)}] GameMode.SpawnAtLocation returned null for '{prefab.name}' on '{name}'.", this);
                return;
            }

            _hasSpawned = true;
            OnEntitySpawned(_spawnedEntity);
        }

        /// <summary>
        /// Called on the server right after the <see cref="IEntity"/> is spawned by the active <see cref="IGameMode"/>.
        /// Override to configure the spawned entity.
        /// </summary>
        protected virtual void OnEntitySpawned(IEntity entity) { }

        private static bool IsWorldRestoring()
        {
            return GameInstance.Instance is Component instanceComp
                && instanceComp.TryGetComponent<WorldPersistenceService>(out var persistence)
                && persistence.IsRestoring;
        }

#if UNITY_EDITOR
        private GameObject? _previewInstance;
        private GameObject? _previewedPrefab;
        private bool _previewRefreshScheduled;

        private void OnValidate()
        {
            if (!Application.isPlaying)
            {
                SchedulePreviewRefresh();
            }
        }

        private void SchedulePreviewRefresh()
        {
            if (_previewRefreshScheduled) return;
            _previewRefreshScheduled = true;

            EditorApplication.delayCall += () =>
            {
                _previewRefreshScheduled = false;
                if (this == null || Application.isPlaying) return;
                RefreshPreview();
            };
        }

        private void RefreshPreview()
        {
            if (Application.isPlaying || !isActiveAndEnabled || !showEditorPreview || prefab == null || EditorUtility.IsPersistent(this))
            {
                DestroyPreview();
                return;
            }

            if (_previewInstance != null && _previewedPrefab == prefab)
            {
                SyncPreviewTransform();
                return;
            }

            DestroyPreview();

            GameObject preview = Instantiate(prefab, transform);
            preview.name = $"[Preview] {prefab.name}";
            StripNonVisualComponents(preview);
            SetHideFlagsRecursive(preview, HideFlags.HideAndDontSave | HideFlags.NotEditable);

            _previewInstance = preview;
            _previewedPrefab = prefab;
            SyncPreviewTransform();
        }

        private void SyncPreviewTransform()
        {
            if (_previewInstance == null) return;
            Transform previewTransform = _previewInstance.transform;
            previewTransform.localPosition = Vector3.zero;
            previewTransform.localRotation = Quaternion.identity;
            previewTransform.localScale = Vector3.one;
        }

        private void DestroyPreview()
        {
            if (_previewInstance != null)
            {
                DestroyImmediate(_previewInstance);
                _previewInstance = null;
            }
            _previewedPrefab = null;
        }

        private static void StripNonVisualComponents(GameObject root)
        {
            // Multiple passes handle [RequireComponent] chains cleanly without errors.
            for (int pass = 0; pass < 4; pass++)
            {
                bool removedAny = false;
                Component[] components = root.GetComponentsInChildren<Component>(true);
                for (int i = components.Length - 1; i >= 0; i--)
                {
                    Component? comp = components[i];
                    if (comp == null || IsVisualComponent(comp)) continue;

                    DestroyImmediate(comp, allowDestroyingAssets: false);
                    removedAny = true;
                }

                if (!removedAny) break;
            }
        }

        private static bool IsVisualComponent(Component comp)
        {
            return comp is Transform
                || comp is MeshFilter
                || comp is Renderer
                || comp is LODGroup;
        }

        private static void SetHideFlagsRecursive(GameObject root, HideFlags flags)
        {
            root.hideFlags = flags;
            Transform t = root.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                SetHideFlagsRecursive(t.GetChild(i).gameObject, flags);
            }
        }

        private void OnDrawGizmos()
        {
            Gizmos.color = new Color(0.2f, 0.85f, 1f, 0.75f);
            Gizmos.DrawWireSphere(transform.position, 0.25f);
            Gizmos.DrawRay(transform.position, transform.forward * 0.75f);

            if (!Application.isPlaying && TryGetPreviewBounds(out Bounds bounds))
            {
                // Invisible solid cube so clicking the preview in Scene view selects this EntitySpawner.
                Gizmos.color = new Color(0f, 0f, 0f, 0f);
                Gizmos.DrawCube(bounds.center, bounds.size);
            }
        }

        private const string WrapMenuPath = "GameObject/SandboxGameFramework/Wrap in EntitySpawner";

        [MenuItem(WrapMenuPath, true, 10)]
        private static bool ValidateWrapInEntitySpawner()
        {
            GameObject[] selected = Selection.gameObjects;
            if (selected == null || selected.Length == 0) return false;

            for (int i = 0; i < selected.Length; i++)
            {
                if (TryResolveWrappablePrefab(selected[i], out _, out _))
                {
                    return true;
                }
            }

            return false;
        }

        [MenuItem(WrapMenuPath, false, 10)]
        private static void WrapInEntitySpawner(MenuCommand menuCommand)
        {
            // Unity invokes GameObject/ MenuItems once per selected object; process the whole selection once.
            if (menuCommand.context != null && Selection.gameObjects.Length > 1 && menuCommand.context != Selection.activeGameObject)
            {
                return;
            }

            var processedRoots = new System.Collections.Generic.HashSet<GameObject>();
            var createdSpawners = new System.Collections.Generic.List<Object>();

            Undo.IncrementCurrentGroup();
            int undoGroup = Undo.GetCurrentGroup();
            Undo.SetCurrentGroupName("Wrap in EntitySpawner");

            GameObject[] selected = Selection.gameObjects;
            for (int i = 0; i < selected.Length; i++)
            {
                if (!TryResolveWrappablePrefab(selected[i], out GameObject instanceRoot, out GameObject prefabAsset))
                {
                    continue;
                }

                if (!processedRoots.Add(instanceRoot))
                {
                    continue;
                }

                Transform sourceTransform = instanceRoot.transform;
                Transform? parent = sourceTransform.parent;
                int siblingIndex = sourceTransform.GetSiblingIndex();
                Vector3 position = sourceTransform.position;
                Quaternion rotation = sourceTransform.rotation;

                var spawnerGo = new GameObject($"{instanceRoot.name} (Spawner)");
                UnityEngine.SceneManagement.SceneManager.MoveGameObjectToScene(spawnerGo, instanceRoot.scene);
                spawnerGo.transform.SetParent(parent, worldPositionStays: false);
                spawnerGo.transform.SetPositionAndRotation(position, rotation);
                spawnerGo.transform.SetSiblingIndex(siblingIndex);

                EntitySpawner spawner = spawnerGo.AddComponent<EntitySpawner>();
                spawner.Prefab = prefabAsset;

                Undo.RegisterCreatedObjectUndo(spawnerGo, "Wrap in EntitySpawner");
                Undo.DestroyObjectImmediate(instanceRoot);

                createdSpawners.Add(spawnerGo);
            }

            Undo.CollapseUndoOperations(undoGroup);

            if (createdSpawners.Count > 0)
            {
                Selection.objects = createdSpawners.ToArray();
            }
        }

        private static bool TryResolveWrappablePrefab(GameObject target, out GameObject instanceRoot, out GameObject prefabAsset)
        {
            instanceRoot = null!;
            prefabAsset = null!;

            if (target == null || EditorUtility.IsPersistent(target)) return false;
            if (!PrefabUtility.IsPartOfPrefabInstance(target)) return false;

            GameObject? root = PrefabUtility.GetNearestPrefabInstanceRoot(target);
            if (root == null) return false;

            GameObject? asset = PrefabUtility.GetCorrespondingObjectFromSource(root);
            if (asset == null || !asset.TryGetComponent<IEntity>(out _)) return false;

            instanceRoot = root;
            prefabAsset = asset;
            return true;
        }

        private void OnDrawGizmosSelected()
        {
            if (Application.isPlaying) return;
            if (!TryGetPreviewBounds(out Bounds bounds)) return;

            Gizmos.color = new Color(0.2f, 0.8f, 1f, 0.8f);
            Gizmos.DrawWireCube(bounds.center, bounds.size);
        }

        private bool TryGetPreviewBounds(out Bounds bounds)
        {
            if (_previewInstance != null)
            {
                Renderer[] renderers = _previewInstance.GetComponentsInChildren<Renderer>();
                if (renderers.Length > 0)
                {
                    bounds = renderers[0].bounds;
                    for (int i = 1; i < renderers.Length; i++)
                    {
                        bounds.Encapsulate(renderers[i].bounds);
                    }
                    return true;
                }
            }

            if (prefab != null)
            {
                bounds = new Bounds(transform.position, Vector3.one * 0.5f);
                return true;
            }

            bounds = default;
            return false;
        }
#endif
    }

#if UNITY_EDITOR
    [CustomEditor(typeof(EntitySpawner))]
    public class EntitySpawnerEditor : Editor
    {
        public override void OnInspectorGUI()
        {
            DrawDefaultInspector();

            var spawner = (EntitySpawner)target;
            GameObject? prefab = spawner.Prefab;
            if (prefab == null) return;

            string assetPath = AssetDatabase.GetAssetPath(prefab);
            if (!IsInResourcesFolder(assetPath))
            {
                EditorGUILayout.HelpBox(
                    $"Prefab '{prefab.name}' is not inside a Resources folder (path: '{assetPath}'). " +
                    "WorldPersistenceService will not be able to reload it via Resources.Load.",
                    MessageType.Error);
            }
        }

        private static bool IsInResourcesFolder(string assetPath)
        {
            if (string.IsNullOrEmpty(assetPath)) return false;
            return assetPath.IndexOf("/Resources/", System.StringComparison.OrdinalIgnoreCase) >= 0;
        }
    }
#endif
}
