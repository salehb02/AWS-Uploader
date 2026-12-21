using System;
using UnityEditor;

namespace DevDude.AddressablesUploader
{
    public enum SecretKind
    {
        S3SecretKey,
        ArvanApiKey,
        S3AccessKey
    }

    /// <summary>
    /// Stores credentials in EditorPrefs, per settings asset, so they stay on this machine and never enter
    /// the asset or version control. Each teammate can use their own keys. An environment variable, when
    /// set, takes precedence, so CI machines need nothing stored.
    /// </summary>
    public static class SecretStore
    {
        // Kept from earlier versions so stored secrets survive the rename.
        private const string Prefix = "DevDude.AWSUploader.Secret.";

        /// <summary>The environment variable that overrides the stored value, for CI.</summary>
        public static string EnvironmentVariable(SecretKind kind)
        {
            switch (kind)
            {
                case SecretKind.S3AccessKey: return "ADDRESSABLES_UPLOAD_ACCESS_KEY";
                case SecretKind.S3SecretKey: return "ADDRESSABLES_UPLOAD_SECRET_KEY";
                case SecretKind.ArvanApiKey: return "ADDRESSABLES_UPLOAD_ARVAN_API_KEY";
                default: throw new ArgumentOutOfRangeException(nameof(kind), kind, null);
            }
        }

        /// <summary>True when the value comes from <see cref="EnvironmentVariable"/>.</summary>
        public static bool FromEnvironment(SecretKind kind)
        {
            return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvironmentVariable(kind)));
        }

        /// <summary>The environment variable when set, otherwise the value stored on this computer.</summary>
        public static string Get(UploaderSettings settings, SecretKind kind)
        {
            return FromEnvironment(kind)
                ? Environment.GetEnvironmentVariable(EnvironmentVariable(kind)).Trim()
                : GetStored(settings, kind);
        }

        /// <summary>The value stored on this computer, ignoring the environment.</summary>
        public static string GetStored(UploaderSettings settings, SecretKind kind)
        {
            var key = GetPrefKey(settings, kind);
            return key == null ? null : NullIfEmpty(EditorPrefs.GetString(key, ""));
        }

        public static bool Has(UploaderSettings settings, SecretKind kind)
        {
            return !string.IsNullOrEmpty(Get(settings, kind));
        }

        /// <summary>False when the settings asset is not saved yet and has no GUID to key the secret on.</summary>
        public static bool CanStore(UploaderSettings settings)
        {
            return GetPrefKey(settings, SecretKind.S3SecretKey) != null;
        }

        /// <summary>Stores the value; an empty value removes it.</summary>
        public static void Set(UploaderSettings settings, SecretKind kind, string value)
        {
            var key = GetPrefKey(settings, kind);

            if (key == null)
                return;

            value = value?.Trim();

            if (string.IsNullOrEmpty(value))
                EditorPrefs.DeleteKey(key);
            else
                EditorPrefs.SetString(key, value);
        }

        private static string GetPrefKey(UploaderSettings settings, SecretKind kind)
        {
            if (settings == null)
                return null;

            var guid = AssetDatabase.AssetPathToGUID(AssetDatabase.GetAssetPath(settings));
            return string.IsNullOrEmpty(guid) ? null : $"{Prefix}{guid}.{kind}";
        }

        private static string NullIfEmpty(string value)
        {
            return string.IsNullOrEmpty(value) ? null : value;
        }
    }
}
