using System;
using UnityEditor;
using UnityEngine;

namespace DevDude.AddressablesUploader
{
    internal enum StatusKind
    {
        Ok,
        Warning,
        Error,
        Info
    }

    /// <summary>
    /// Shared IMGUI styles and widgets for the uploader window and settings inspector.
    /// </summary>
    internal static class UploaderGUI
    {
        private static GUIStyle _card;
        private static GUIStyle _cardTitle;
        private static GUIStyle _hint;
        private static GUIStyle _primaryButton;

        public static GUIStyle Hint => _hint ??= new GUIStyle(EditorStyles.wordWrappedMiniLabel) { richText = true };

        public static GUIStyle PrimaryButtonStyle => _primaryButton ??= new GUIStyle(GUI.skin.button)
        {
            fontSize = 13,
            fontStyle = FontStyle.Bold,
            fixedHeight = 30
        };

        private static GUIStyle CardStyle => _card ??= new GUIStyle(EditorStyles.helpBox)
        {
            padding = new RectOffset(10, 10, 8, 10),
            margin = new RectOffset(4, 4, 4, 6)
        };

        private static GUIStyle CardTitleStyle => _cardTitle ??= new GUIStyle(EditorStyles.boldLabel) { fontSize = 13 };

        public static Color AddColor => EditorGUIUtility.isProSkin ? new Color(0.45f, 0.75f, 1f) : new Color(0.1f, 0.35f, 0.75f);
        public static Color DeleteColor => EditorGUIUtility.isProSkin ? new Color(1f, 0.55f, 0.5f) : new Color(0.75f, 0.15f, 0.1f);

        public static GUIContent StatusIcon(StatusKind kind)
        {
            switch (kind)
            {
                case StatusKind.Ok: return EditorGUIUtility.IconContent("TestPassed");
                case StatusKind.Warning: return EditorGUIUtility.IconContent("console.warnicon.sml");
                case StatusKind.Error: return EditorGUIUtility.IconContent("console.erroricon.sml");
                default: return EditorGUIUtility.IconContent("console.infoicon.sml");
            }
        }

        /// <summary>Begins a boxed section with a title. Dispose to end it.</summary>
        public static IDisposable Card(string title, Action headerButtons = null)
        {
            EditorGUILayout.BeginVertical(CardStyle);

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(title, CardTitleStyle);
                GUILayout.FlexibleSpace();
                headerButtons?.Invoke();
            }

            EditorGUILayout.Space(2);
            return new EndVerticalScope();
        }

        /// <summary>One line with a status icon, text and an optional button. Returns true when clicked.</summary>
        public static bool StatusRow(StatusKind kind, string text, string buttonLabel = null)
        {
            var clicked = false;

            using (new EditorGUILayout.HorizontalScope())
            {
                GUILayout.Label(StatusIcon(kind), GUILayout.Width(18), GUILayout.Height(18));
                GUILayout.Label(text, EditorStyles.wordWrappedLabel);

                if (!string.IsNullOrEmpty(buttonLabel))
                    clicked = GUILayout.Button(buttonLabel, EditorStyles.miniButton, GUILayout.ExpandWidth(false));
            }

            return clicked;
        }

        /// <summary>The main action of a section, drawn tinted.</summary>
        public static bool PrimaryButton(string text, params GUILayoutOption[] options)
        {
            var previous = GUI.backgroundColor;
            GUI.backgroundColor = EditorGUIUtility.isProSkin ? new Color(0.55f, 0.8f, 1f) : new Color(0.7f, 0.85f, 1f);
            var clicked = GUILayout.Button(text, PrimaryButtonStyle, options);
            GUI.backgroundColor = previous;
            return clicked;
        }

        /// <summary>Field backed by <see cref="SecretStore"/>, with a Clear button. Masked unless <paramref name="masked"/> is false.</summary>
        public static void SecretField(UploaderSettings settings, SecretKind kind, GUIContent label, bool masked = true)
        {
            if (SecretStore.FromEnvironment(kind))
            {
                StatusRow(StatusKind.Info, $"{label.text}: using {SecretStore.EnvironmentVariable(kind)} from the environment.");
                return;
            }

            if (!SecretStore.CanStore(settings))
            {
                StatusRow(StatusKind.Warning, $"Save this asset before entering the {label.text}.");
                return;
            }

            var current = SecretStore.GetStored(settings, kind) ?? "";

            using (new EditorGUILayout.HorizontalScope())
            {
                EditorGUI.BeginChangeCheck();
                var value = masked
                    ? EditorGUILayout.PasswordField(label, current)
                    : EditorGUILayout.TextField(label, current);

                if (EditorGUI.EndChangeCheck())
                    SecretStore.Set(settings, kind, value);

                using (new EditorGUI.DisabledScope(current.Length == 0))
                {
                    if (GUILayout.Button(new GUIContent("Clear", "Remove it from this computer"),
                            EditorStyles.miniButton, GUILayout.Width(42)))
                    {
                        SecretStore.Set(settings, kind, null);
                        GUI.FocusControl(null);
                    }
                }
            }
        }

        /// <summary>A foldout whose state survives domain reloads for this editor session.</summary>
        public static bool Foldout(string key, string label)
        {
            var expanded = SessionState.GetBool("DevDude.AddressablesUploader." + key, false);
            var newExpanded = EditorGUILayout.Foldout(expanded, label, true);

            if (newExpanded != expanded)
                SessionState.SetBool("DevDude.AddressablesUploader." + key, newExpanded);

            return newExpanded;
        }

        private sealed class EndVerticalScope : IDisposable
        {
            public void Dispose()
            {
                EditorGUILayout.EndVertical();
            }
        }
    }
}
