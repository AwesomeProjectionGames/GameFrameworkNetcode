#nullable enable

namespace UnityGameFrameworkImplementations.Core.Netcode.Persistence
{
    /// <summary>
    /// Identifies the lifecycle phase that triggered a <see cref="SavedNetworkVariable{T}.OnAnyChange"/>
    /// or <see cref="SavedMemoryPackNetVar{T}.OnAnyChange"/> notification.
    /// </summary>
    public enum NetVarChangeSource
    {
        /// <summary>Immediate execution during <c>Bind()</c> (typically in <c>Awake</c>).</summary>
        LocalInit,

        /// <summary>Initial network synchronization on spawn or late-join (<c>OnInitialize</c> / <c>ReadField</c>).</summary>
        NetworkSync,

        /// <summary>Runtime change during active gameplay (server write or network delta).</summary>
        Live,

        /// <summary>Restoration from a persistence snapshot (<c>RestoreBytes</c>, including unchanged values, and replicated restore deltas on remote clients).</summary>
        Restore
    }

    public static class NetVarChangeSourceExtensions
    {
        /// <summary>
        /// Returns <c>true</c> when state should be applied immediately without playing live animations, transitions, or SFX.
        /// </summary>
        public static bool IsInstant(this NetVarChangeSource source) => source != NetVarChangeSource.Live;
    }
}
