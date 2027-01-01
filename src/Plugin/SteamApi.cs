using System;
using System.Reflection;

namespace StageTourEnhanced
{
    /// The parts of Facepunch.Steamworks the ownership check needs. The game ships it under another assembly name
    /// on each system, so a direct reference to the Windows one can't load on native Linux.
    internal sealed class SteamApi
    {
        internal static readonly string[] AssemblyNames = { "Facepunch.Steamworks.Win64", "Facepunch.Steamworks.Posix" };
        private static SteamApi _found;

        private readonly PropertyInfo _isValid, _appId, _isSubscribed;

        internal SteamApi(Type client, Type apps)
        {
            _isValid = Static(client, "IsValid");
            _appId = Static(client, "AppId");
            _isSubscribed = Static(apps, "IsSubscribed");
        }

        /// The Steam library the game came with, or null if there is none.
        public static SteamApi Find()
        {
            if (_found != null) return _found;
            foreach (var name in AssemblyNames)
            {
                var client = Type.GetType("Steamworks.SteamClient, " + name, throwOnError: false);
                var apps = Type.GetType("Steamworks.SteamApps, " + name, throwOnError: false);
                if (client != null && apps != null) return _found = new SteamApi(client, apps);
            }
            return null;
        }

        public bool IsValid => Read<bool>(_isValid.GetValue(null), "IsValid");
        public bool IsSubscribed => Read<bool>(_isSubscribed.GetValue(null), "IsSubscribed");

        public uint AppId
        {
            get
            {
                var id = _appId.GetValue(null);
                var type = id.GetType();
                var value = type.GetField("Value")?.GetValue(id) ?? type.GetProperty("Value")?.GetValue(id);
                return Read<uint>(value, "AppId.Value");
            }
        }

        // A member of another type counts as missing, as it would with a direct reference.
        private static T Read<T>(object value, string name) =>
            value is T t ? t : throw new MissingMemberException($"{name} isn't a {typeof(T).Name}");

        private static PropertyInfo Static(Type type, string name) =>
            type.GetProperty(name, BindingFlags.Public | BindingFlags.Static) ?? throw new MissingMemberException(type.FullName, name);
    }
}
