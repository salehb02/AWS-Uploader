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
    /// the asset or version control. Each teammate can use their own keys.
    /// </summary>
    public static class SecretStore
    {
        // Kept from earlier versions so stored secrets survive the rename.
        private const string Prefix = "DevDude.AWSUploader.Secret.";

        public static string Get(UploaderSettings settings, SecretKind kind)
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
