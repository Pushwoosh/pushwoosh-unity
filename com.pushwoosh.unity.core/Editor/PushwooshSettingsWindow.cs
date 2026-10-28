#if UNITY_EDITOR
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEditor;
using UnityEngine;

namespace PushwooshSDK.Editor
{
    public sealed class PushwooshSettingsWindow : EditorWindow
    {
        [MenuItem("Window/Pushwoosh SDK Setup")]
        public static void ShowWindow()
        {
            var window = GetWindow<PushwooshSettingsWindow>(false, _title);
            window.minSize = new Vector2(420, 460);
            window.Show();
        }

        private const string _title = "Pushwoosh SDK Setup";
        private static readonly string _resourcesDir = Path.Combine("Assets", "Pushwoosh", "Resources");
        private static readonly string _assetPath = Path.Combine(_resourcesDir, "PushwooshSettings.asset");
        private static readonly Regex _codePattern = new Regex(@"^[A-Z0-9]{5}-[A-Z0-9]{5}$");
        private static readonly string[] _iosChannels = { "Swift Package Manager", "CocoaPods" };

        // Optional Swift package products, the iOS build postprocessor has the same names in its product table
        private static readonly string[] _iosModuleNames = {
            "PushwooshLiveActivities", "PushwooshInboxKit", "PushwooshInApp", "PushwooshVoIP",
            "PushwooshForegroundPush", "PushwooshKeychain", "PushwooshGRPC", "PushwooshGeozones"
        };

        private string _code = "";
        private string _error = "";
        private bool _editing = false;
        private bool _iosUseCocoaPods = false;
        private List<string> _iosModules = new List<string>();

        private void OnEnable()
        {
            var settings = LoadSettings();
            _code = settings != null ? settings.ApplicationCode ?? "" : "";
            _editing = string.IsNullOrEmpty(_code);

            if (settings != null)
            {
                var so = new SerializedObject(settings);
                _iosUseCocoaPods = so.FindProperty("_iosUseCocoaPods").boolValue;
                var modules = so.FindProperty("_iosModules");
                for (int i = 0; i < modules.arraySize; i++)
                    _iosModules.Add(modules.GetArrayElementAtIndex(i).stringValue);
            }
        }

        private void OnGUI()
        {
            DrawApplicationCode();
            DrawIOS();
        }

        private void DrawApplicationCode()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Pushwoosh Application Code", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            if (!_editing && _codePattern.IsMatch(_code))
            {
                EditorGUILayout.HelpBox("Configured: " + _code, MessageType.Info);
                EditorGUILayout.Space();

                if (GUILayout.Button("Edit"))
                {
                    _editing = true;
                    _error = "";
                }
                return;
            }

            EditorGUILayout.LabelField("Format: XXXXX-XXXXX (find it in your Pushwoosh Control Panel)");
            _code = EditorGUILayout.TextField("Application Code", _code).Trim().ToUpperInvariant();

            if (!string.IsNullOrEmpty(_error))
                EditorGUILayout.HelpBox(_error, MessageType.Error);

            EditorGUILayout.Space();

            if (GUILayout.Button("Save"))
                Save();

            EditorGUILayout.Space();
            EditorGUILayout.HelpBox(
                "Alternatively, set the code from code before Pushwoosh.Instance is used:\n" +
                "Pushwoosh.ApplicationCode = \"XXXXX-XXXXX\";",
                MessageType.Info);
        }

        private void DrawIOS()
        {
            EditorGUILayout.Space();
            EditorGUILayout.LabelField("iOS", EditorStyles.boldLabel);
            EditorGUILayout.Space();

            EditorGUI.BeginChangeCheck();
            bool useCocoaPods = EditorGUILayout.Popup("iOS SDK from", _iosUseCocoaPods ? 1 : 0, _iosChannels) == 1;

            EditorGUILayout.Space();
            EditorGUILayout.LabelField("Modules (Swift Package Manager only)");
            var modules = new List<string>();
            using (new EditorGUI.DisabledScope(useCocoaPods))
            {
                foreach (var module in _iosModuleNames)
                {
                    if (EditorGUILayout.ToggleLeft(module, _iosModules.Contains(module)))
                        modules.Add(module);
                }
            }

            if (EditorGUI.EndChangeCheck())
            {
                _iosUseCocoaPods = useCocoaPods;
                _iosModules = modules;
                SaveIOS();
            }
        }

        private void SaveIOS()
        {
            var settings = LoadOrCreateSettings();
            var so = new SerializedObject(settings);
            so.FindProperty("_iosUseCocoaPods").boolValue = _iosUseCocoaPods;
            var modules = so.FindProperty("_iosModules");
            modules.arraySize = _iosModules.Count;
            for (int i = 0; i < _iosModules.Count; i++)
                modules.GetArrayElementAtIndex(i).stringValue = _iosModules[i];
            so.ApplyModifiedProperties();
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();
        }

        private void Save()
        {
            if (!_codePattern.IsMatch(_code))
            {
                _error = "Invalid format. Expected: XXXXX-XXXXX (letters and digits).";
                return;
            }

            var settings = LoadOrCreateSettings();
            var so = new SerializedObject(settings);
            so.FindProperty("_applicationCode").stringValue = _code;
            so.ApplyModifiedProperties();
            EditorUtility.SetDirty(settings);
            AssetDatabase.SaveAssets();

            _error = "";
            _editing = false;
        }

        private static PushwooshSettings LoadSettings()
        {
            return AssetDatabase.LoadAssetAtPath<PushwooshSettings>(_assetPath);
        }

        private static PushwooshSettings LoadOrCreateSettings()
        {
            if (!Directory.Exists(_resourcesDir))
                Directory.CreateDirectory(_resourcesDir);

            var settings = LoadSettings();
            if (settings == null)
            {
                settings = CreateInstance<PushwooshSettings>();
                AssetDatabase.CreateAsset(settings, _assetPath);
            }
            return settings;
        }
    }
}
#endif
