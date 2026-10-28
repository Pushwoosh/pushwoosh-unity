using UnityEngine;
using UnityEditor;
using UnityEditor.Callbacks;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Diagnostics;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Xml;

#if UNITY_IOS
using UnityEditor.iOS.Xcode;
#endif

public class PushwooshBuildManager 
{

	#if UNITY_IOS
    [PostProcessBuild(999)]
    public static void OnPostProcessBuild(BuildTarget buildTarget, string path)
    {
		if (buildTarget == BuildTarget.iOS) {
        	string preprocessorPath = path + "/Classes/Preprocessor.h";
        	string text = File.ReadAllText(preprocessorPath);
        	text = text.Replace("UNITY_USES_REMOTE_NOTIFICATIONS 0", "UNITY_USES_REMOTE_NOTIFICATIONS 1");
        	File.WriteAllText(preprocessorPath, text);
		}
    }
    #endif

	[PostProcessBuild]
	private static void onPostProcessBuildPlayer(BuildTarget target, string pathToBuiltProject) {
#if UNITY_IOS
		if (target == BuildTarget.iOS) {
			UnityEngine.Debug.Log ("Path to built project: " + pathToBuiltProject);

			string projPath = pathToBuiltProject + "/Unity-iPhone.xcodeproj/project.pbxproj";
			UnityEngine.Debug.Log ("Project Path: " + projPath);

			PBXProject proj = new PBXProject();
			proj.ReadFromString(File.ReadAllText(projPath));
			string projTarget = proj.GetUnityMainTargetGuid();
			string frameworkTarget = proj.GetUnityFrameworkTargetGuid();
			UnityEngine.Debug.Log ("Project Target: " + projTarget);

			proj.AddFrameworkToProject(projTarget, "Security.framework", false);
			proj.AddFrameworkToProject(frameworkTarget, "UserNotifications.framework", false);
			proj.AddBuildProperty(projTarget, "OTHER_LDFLAGS", "-ObjC -lz -lstdc++");

            string entitlementsSource = FindEntitlementsPlist();
            if (entitlementsSource != null)
            {
                File.Copy(entitlementsSource, pathToBuiltProject + "/Entitlements.plist", true);
                proj.AddBuildProperty(projTarget, "CODE_SIGN_ENTITLEMENTS", "Entitlements.plist");
            }

			File.WriteAllText(projPath, proj.WriteToString());

			// Add Background Modes -> Remote notifications
			string plistPath = pathToBuiltProject + "/Info.plist";
			PlistDocument plist = new PlistDocument();
			plist.ReadFromFile(plistPath);
			PlistElementArray bgModes = plist.root["UIBackgroundModes"] as PlistElementArray;
			if (bgModes == null)
				bgModes = plist.root.CreateArray("UIBackgroundModes");
			bool hasRemote = false;
			foreach (var mode in bgModes.values)
			{
				if (mode.AsString() == "remote-notification")
				{
					hasRemote = true;
					break;
				}
			}
			if (!hasRemote)
				bgModes.AddString("remote-notification");
			plist.WriteToFile(plistPath);

			string deploymentTarget = proj.GetBuildPropertyForAnyConfig(projTarget, "IPHONEOS_DEPLOYMENT_TARGET");
			string[] targets = { projTarget, frameworkTarget };
			SerializedObject settings = LoadSettings();
			string cocoaPodsReason = CocoaPodsReason(pathToBuiltProject, deploymentTarget, settings);
			UpdateCocoaPodsDependencies(cocoaPodsReason != null && IsEDM4UInstalled() ? GetIOSSDKVersion() : null);
			if (cocoaPodsReason == null) {
				AddSwiftPackages(projPath, targets, GetIOSSDKVersion(), SelectedSwiftPackageProducts(settings));
				RemovePodfilePods(pathToBuiltProject);
				AddWorkspace(pathToBuiltProject);
			} else {
				string message = "Pushwoosh: iOS SDK is added with CocoaPods" + (RemoveSwiftPackages(projPath, targets) ? ", Swift packages of a previous export are removed," : "") + " because " + cocoaPodsReason;
				if (UseCocoaPods(settings))
					UnityEngine.Debug.Log(message);
				else
					UnityEngine.Debug.LogWarning(message);
				WarnModulesOnCocoaPods(settings);
				GeneratePodfile(pathToBuiltProject, deploymentTarget);
				RunPodInstall(pathToBuiltProject);
			}
		}
#endif

		if (target == BuildTarget.WP8Player) {
			postProcessWP8Build(pathToBuiltProject);
		}
	}

	private static string FindEntitlementsPlist() {
		string[] searchPaths = {
			"Assets/Plugins/iOS/Entitlements.plist",
			"Packages/com.pushwoosh.unity.ios/Plugins/iOS/Entitlements.plist"
		};

		foreach (string path in searchPaths) {
			string fullPath = Path.GetFullPath(path);
			if (File.Exists(fullPath))
				return fullPath;
		}

		return null;
	}

	private static bool IsEDM4UInstalled() {
		return System.Type.GetType("Google.IOSResolver, Google.IOSResolver") != null ||
		       System.Type.GetType("Google.IOSResolver, Unity.IOSResolver") != null;
	}

	private static string GetIOSSDKVersion() {
		string[] searchPaths = {
			"Assets/Pushwoosh/Editor/PushwooshIOSDependencies.xml",
			"Assets/Editor/PushwooshIOSDependencies.xml",
			"Packages/com.pushwoosh.unity.ios/Editor/PushwooshIOSDependencies.xml"
		};

		foreach (string xmlPath in searchPaths) {
			if (File.Exists(xmlPath)) {
				string content = File.ReadAllText(xmlPath);
				var match = Regex.Match(content, @"PushwooshXCFramework.*?version=""([0-9.]+)""");
				if (match.Success) {
					return match.Groups[1].Value;
				}
			}
		}
		return null;
	}

	private static string DeploymentTarget(string exported, string playerSettings) {
		System.Version version;
		if (!System.Version.TryParse(exported, out version) && !System.Version.TryParse(playerSettings, out version))
			return "15.0";
		return version < new System.Version(15, 0) ? "15.0" : version.ToString();
	}

	private static void GeneratePodfile(string path, string deploymentTarget) {
		if (IsEDM4UInstalled()) {
			UnityEngine.Debug.Log("Pushwoosh: EDM4U detected, skipping Podfile generation");
			return;
		}

		string podfilePath = Path.Combine(path, "Podfile");
		if (File.Exists(podfilePath)) {
			string existing = File.ReadAllText(podfilePath);
			if (existing.Contains("PushwooshXCFramework")) {
				UnityEngine.Debug.Log("Pushwoosh: Podfile already contains PushwooshXCFramework, skipping generation");
				return;
			}
		}

		string iosVersion = GetIOSSDKVersion();
		if (string.IsNullOrEmpty(iosVersion)) {
			UnityEngine.Debug.LogWarning("Pushwoosh: Could not detect iOS SDK version from PushwooshIOSDependencies.xml");
			return;
		}

		string podfileContent =
			"source 'https://cdn.cocoapods.org/'\n" +
			"platform :ios, '" + DeploymentTarget(deploymentTarget, PlayerSettings.iOS.targetOSVersionString) + "'\n\n" +
			"target 'UnityFramework' do\n" +
			"  pod 'PushwooshXCFramework', '" + iosVersion + "'\n" +
			"end\n\n" +
			"target 'Unity-iPhone' do\n" +
			"end\n";

		File.WriteAllText(podfilePath, podfileContent);
		UnityEngine.Debug.Log("Pushwoosh: Podfile generated with PushwooshXCFramework " + iosVersion);
	}

	private static bool RunPodInstall(string path) {
		try {
			ProcessStartInfo psi = new ProcessStartInfo() {
				FileName = "/bin/bash",
				Arguments = "-l -c \"cd \\\"" + path + "\\\" && pod install\"",
				UseShellExecute = false,
				RedirectStandardOutput = true,
				RedirectStandardError = true,
				CreateNoWindow = true
			};

			Process process = Process.Start(psi);
			string output = process.StandardOutput.ReadToEnd();
			string error = process.StandardError.ReadToEnd();
			process.WaitForExit();

			if (process.ExitCode == 0) {
				UnityEngine.Debug.Log("Pushwoosh: pod install succeeded\n" + output);
			} else {
				UnityEngine.Debug.LogWarning("Pushwoosh: pod install failed (exit code " + process.ExitCode + ")\n" + error + "\n" + output);
				UnityEngine.Debug.LogWarning("Pushwoosh: Run 'pod install' manually in " + path);
			}
			return process.ExitCode == 0;
		} catch (System.Exception e) {
			UnityEngine.Debug.LogWarning("Pushwoosh: Could not run pod install: " + e.Message + "\nRun 'pod install' manually in " + path);
			return false;
		}
	}

#if UNITY_IOS
	private const string PushwooshPackageURL = "https://github.com/Pushwoosh/Pushwoosh-XCFramework.git";
	private const string GeozonesPackageURL = "https://github.com/Pushwoosh/PushwooshGeozones-XCFramework.git";
	private const string CocoaPodsDependenciesPath = "Assets/Pushwoosh/Editor/PushwooshCocoaPodsDependencies.xml";

	private class SwiftPackageProduct {
		public readonly string url;
		public readonly string name;
		public readonly bool module;

		public SwiftPackageProduct(string url, string name, bool module) {
			this.url = url;
			this.name = name;
			this.module = module;
		}
	}

	// Linked into UnityFramework (the plugin imports them) and into Unity-iPhone (Xcode embeds them into the app).
	// Modules are added when selected in Window > Pushwoosh SDK Setup, PushwooshSettingsWindow lists the same names.
	private static readonly SwiftPackageProduct[] SwiftPackageProducts = {
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshFramework", false),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshCore", false),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshBridge", false),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshLiveActivities", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshInboxKit", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshInApp", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshVoIP", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshForegroundPush", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshKeychain", true),
		new SwiftPackageProduct(PushwooshPackageURL, "PushwooshGRPC", true),
		new SwiftPackageProduct(GeozonesPackageURL, "PushwooshGeozones", true),
	};

	// Swift package API appeared in Unity 2021.3.15, reflection keeps the script compiling on older versions
	private static readonly MethodInfo AddPackageReferenceMethod = typeof(PBXProject).GetMethod("AddRemotePackageReferenceAtVersion", new[] { typeof(string), typeof(string) });
	private static readonly MethodInfo AddPackageFrameworkMethod = typeof(PBXProject).GetMethod("AddRemotePackageFrameworkToProject", new[] { typeof(string), typeof(string), typeof(string), typeof(bool) });

	private static readonly Regex PbxObjectStart = new Regex(@"^\t\t([0-9A-F]{24})\b.*?= \{(.*)$");
	private static readonly Regex PbxListEntry = new Regex(@"^\s*([0-9A-F]{24})\s*(/\*.*\*/)?\s*,\s*$");

	private static readonly Regex DependenciesFile = new Regex(@"[/\\]Editor[/\\].*Dependencies\.xml$");
	private static readonly Regex XmlComment = new Regex(@"<!--.*?-->", RegexOptions.Singleline);
	private static readonly Regex XmlPod = new Regex(@"<iosPod\s[^>]*\bname\s*=\s*[""'](PushwooshXCFramework[^""']*)[""']");
	private static readonly Regex PodfilePod = new Regex(@"^\s*pod\s+['""](PushwooshXCFramework[^'""]*)['""]", RegexOptions.Multiline);
	private static readonly Regex PodfilePodLine = new Regex(@"^[ \t]*pod\s+['""]PushwooshXCFramework[^'""]*['""].*\n?", RegexOptions.Multiline);
	// What GeneratePodfile writes, with any versions: a CocoaPods export of the plugin, not a pod of the client
	private static readonly Regex GeneratedPodfile = new Regex(@"\Asource 'https://cdn\.cocoapods\.org/'\nplatform :ios, '[0-9.]+'\n\ntarget 'UnityFramework' do\n  pod 'PushwooshXCFramework', '[0-9.]+'\nend\n\ntarget 'Unity-iPhone' do\nend\n\z");

	// EDM4U writes the Podfile (order 40) and runs pod install (order 50) after the first pass,
	// a pod of ours in its Podfile wins over the Swift package
	[PostProcessBuild(100)]
	private static void onPostProcessBuildPlayerAfterPods(BuildTarget target, string pathToBuiltProject) {
		if (target != BuildTarget.iOS)
			return;
		string pod = FindPodfilePod(pathToBuiltProject);
		if (pod == null) {
			RemoveInstalledPod(pathToBuiltProject);
			return;
		}
		string projPath = pathToBuiltProject + "/Unity-iPhone.xcodeproj/project.pbxproj";
		PBXProject proj = new PBXProject();
		proj.ReadFromString(File.ReadAllText(projPath));
		if (RemoveSwiftPackages(projPath, new[] { proj.GetUnityMainTargetGuid(), proj.GetUnityFrameworkTargetGuid() }))
			UnityEngine.Debug.LogWarning("Pushwoosh: iOS SDK is added with CocoaPods, Swift packages of this export are removed, because " + PodReason("the Podfile", pod, "remove the pod or build into a new folder"));
	}

	private static SerializedObject LoadSettings() {
		PushwooshSettings settings = PushwooshSettings.Instance;
		return settings != null ? new SerializedObject(settings) : null;
	}

	private static bool UseCocoaPods(SerializedObject settings) {
		SerializedProperty useCocoaPods = settings != null ? settings.FindProperty("_iosUseCocoaPods") : null;
		return useCocoaPods != null && useCocoaPods.boolValue;
	}

	// Required products and the modules selected in Window > Pushwoosh SDK Setup, in the table order
	private static List<SwiftPackageProduct> SelectedSwiftPackageProducts(SerializedObject settings) {
		List<string> modules = new List<string>();
		SerializedProperty selected = settings != null ? settings.FindProperty("_iosModules") : null;
		for (int i = 0; selected != null && i < selected.arraySize; i++)
			modules.Add(selected.GetArrayElementAtIndex(i).stringValue);

		List<SwiftPackageProduct> products = new List<SwiftPackageProduct>();
		foreach (SwiftPackageProduct product in SwiftPackageProducts) {
			if (!product.module || modules.Contains(product.name))
				products.Add(product);
		}
		return products;
	}

	private static void WarnModulesOnCocoaPods(SerializedObject settings) {
		List<string> modules = new List<string>();
		foreach (SwiftPackageProduct product in SelectedSwiftPackageProducts(settings)) {
			if (product.module)
				modules.Add(product.name);
		}
		if (modules.Count > 0)
			UnityEngine.Debug.LogWarning("Pushwoosh: iOS modules " + string.Join(", ", modules.ToArray()) + " are added only with Swift Package Manager, the CocoaPods export goes without them");
	}

	// Returns why the iOS SDK goes with CocoaPods, null means Swift Package Manager
	private static string CocoaPodsReason(string path, string deploymentTarget, SerializedObject settings) {
		if (UseCocoaPods(settings))
			return "CocoaPods is selected in Window > Pushwoosh SDK Setup";
		if (AddPackageReferenceMethod == null || AddPackageFrameworkMethod == null)
			return "this Unity version has no Swift package API";
		if (string.IsNullOrEmpty(GetIOSSDKVersion()))
			return "PushwooshIOSDependencies.xml has no iOS SDK version";

		// EDM4U installs pods of every *Dependencies.xml and rewrites the Podfile, without it the Podfile of the export counts
		if (IsEDM4UInstalled()) {
			string reason = FindDependenciesPod();
			if (reason != null)
				return reason;
		} else {
			string pod = FindPodfilePod(path);
			if (pod != null && !GeneratedPodfile.IsMatch(File.ReadAllText(Path.Combine(path, "Podfile"))))
				return PodReason("the Podfile", pod, "remove the pod or build into a new folder");
		}

		// Xcode fails on a package product whose minimum iOS is above the target, the pod path builds such projects
		System.Version version;
		string target = deploymentTarget;
		if (!TryParseIOSVersion(target, out version)) {
			// the export can come without IPHONEOS_DEPLOYMENT_TARGET, PlayerSettings still holds the value
			target = PlayerSettings.iOS.targetOSVersionString;
			if (!TryParseIOSVersion(target, out version))
				return null;
		}
		if (version < new System.Version(15, 0))
			return "the iOS deployment target " + target + " is below 15.0. Set Target minimum iOS Version to 15.0 to get it with Swift Package Manager";
		return null;
	}

	private static bool TryParseIOSVersion(string value, out System.Version version) {
		return System.Version.TryParse(value != null && !value.Contains(".") ? value + ".0" : value, out version);
	}

	private static string PodReason(string source, string pod, string hint) {
		if (pod.Contains("/Geozones"))
			hint = "remove the pod and select PushwooshGeozones in Window > Pushwoosh SDK Setup";
		return source + " has pod '" + pod + "'. To get the iOS SDK with Swift Package Manager, " + hint;
	}

	private static string FindDependenciesPod() {
		foreach (string asset in AssetDatabase.GetAllAssetPaths()) {
			if (asset == CocoaPodsDependenciesPath || !DependenciesFile.IsMatch(asset) || !File.Exists(Path.GetFullPath(asset)))
				continue;
			Match pod = XmlPod.Match(XmlComment.Replace(File.ReadAllText(Path.GetFullPath(asset)), ""));
			if (pod.Success)
				return PodReason(asset, pod.Groups[1].Value, "remove the pod");
		}
		return null;
	}

	private static string FindPodfilePod(string path) {
		string podfilePath = Path.Combine(path, "Podfile");
		if (!File.Exists(podfilePath))
			return null;
		Match pod = PodfilePod.Match(File.ReadAllText(podfilePath));
		return pod.Success ? pod.Groups[1].Value : null;
	}

	// On the Swift Package Manager path a pod in the Podfile of the export is left by a previous CocoaPods export:
	// EDM4U would carry it over into its new Podfile, RemoveInstalledPod takes it out of Pods
	private static void RemovePodfilePods(string path) {
		string podfilePath = Path.Combine(path, "Podfile");
		if (!File.Exists(podfilePath))
			return;
		string text = File.ReadAllText(podfilePath);
		string stripped = PodfilePodLine.Replace(text, "");
		if (stripped == text)
			return;
		File.WriteAllText(podfilePath, stripped);
		UnityEngine.Debug.LogWarning("Pushwoosh: pod PushwooshXCFramework of a previous CocoaPods export is removed from the Podfile. The Xcode project keeps its CocoaPods setup: build Unity-iPhone.xcworkspace, or export into a new folder for a project without CocoaPods");
	}

	// Pods keep a pod taken out of the Podfile until pod install, and EDM4U runs it only for pods of its own.
	// Next to the Swift package such a pod puts a second copy of the iOS SDK into the app
	private static void RemoveInstalledPod(string path) {
		string manifestPath = Path.Combine(path, "Pods/Manifest.lock");
		if (!File.Exists(Path.Combine(path, "Podfile")) || !File.Exists(manifestPath) || !File.ReadAllText(manifestPath).Contains("PushwooshXCFramework"))
			return;
		if (!RunPodInstall(path))
			UnityEngine.Debug.LogError("Pushwoosh: Pods of the export still have pod PushwooshXCFramework, with the Swift package the app gets the iOS SDK twice and Xcode fails with \"Multiple commands produce .../PushwooshFramework.framework\". Run 'pod install' in " + path + ", or export into a new folder");
	}

	// A CocoaPods export always had Unity-iPhone.xcworkspace, scripts that build it keep working without pods.
	// pod install adds its project to an existing workspace, so a workspace that is already there is kept as is
	private static void AddWorkspace(string path) {
		string workspacePath = Path.Combine(path, "Unity-iPhone.xcworkspace");
		string contentsPath = Path.Combine(workspacePath, "contents.xcworkspacedata");
		if (File.Exists(contentsPath))
			return;
		Directory.CreateDirectory(workspacePath);
		File.WriteAllText(contentsPath,
			"<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n" +
			"<Workspace\n" +
			"   version = \"1.0\">\n" +
			"   <FileRef\n" +
			"      location = \"group:Unity-iPhone.xcodeproj\">\n" +
			"   </FileRef>\n" +
			"</Workspace>\n");
	}

	// The pod is commented out in PushwooshIOSDependencies.xml, on the CocoaPods channel EDM4U gets it from this file
	private static void UpdateCocoaPodsDependencies(string version) {
		if (version == null) {
			if (File.Exists(CocoaPodsDependenciesPath) && !AssetDatabase.DeleteAsset(CocoaPodsDependenciesPath))
				File.Delete(CocoaPodsDependenciesPath);
			return;
		}
		string text = "<dependencies>\n  <iosPods>\n    <iosPod name=\"PushwooshXCFramework\" version=\"" + version + "\" addToAllTargets=\"true\"/>\n  </iosPods>\n</dependencies>\n";
		if (File.Exists(CocoaPodsDependenciesPath) && File.ReadAllText(CocoaPodsDependenciesPath) == text)
			return;
		Directory.CreateDirectory(Path.GetDirectoryName(CocoaPodsDependenciesPath));
		File.WriteAllText(CocoaPodsDependenciesPath, text);
		AssetDatabase.ImportAsset(CocoaPodsDependenciesPath);
	}

	private static List<string> SwiftPackageURLs() {
		List<string> urls = new List<string>();
		foreach (SwiftPackageProduct product in SwiftPackageProducts) {
			if (!urls.Contains(product.url))
				urls.Add(product.url);
		}
		return urls;
	}

	private static void AddSwiftPackages(string projPath, string[] targets, string version, List<SwiftPackageProduct> products) {
		Dictionary<string, string> packages = new Dictionary<string, string>();
		List<string> removedProducts = new List<string>();
		PBXProject proj = new PBXProject();
		proj.ReadFromString(RemoveSwiftPackageProducts(File.ReadAllText(projPath), targets, SwiftPackageURLs(), version, packages, removedProducts));

		List<string> added = new List<string>();
		foreach (SwiftPackageProduct product in products) {
			if (!packages.ContainsKey(product.url))
				packages[product.url] = (string)AddPackageReferenceMethod.Invoke(proj, new object[] { product.url, version });
			foreach (string target in targets)
				AddPackageFrameworkMethod.Invoke(proj, new object[] { target, product.name, packages[product.url], false });
			added.Add(product.name);
		}

		File.WriteAllText(projPath, proj.WriteToString());
		UnityEngine.Debug.Log("Pushwoosh: iOS SDK is added with Swift Package Manager, version " + version + ": " + string.Join(", ", added.ToArray()) + ". CocoaPods and iOS modules are in Window > Pushwoosh SDK Setup");

		List<string> dropped = new List<string>();
		foreach (SwiftPackageProduct product in SwiftPackageProducts) {
			if (removedProducts.Contains(product.name) && !added.Contains(product.name))
				dropped.Add(product.name);
		}
		if (dropped.Count > 0)
			UnityEngine.Debug.LogWarning("Pushwoosh: " + string.Join(", ", dropped.ToArray()) + " removed from the Xcode project, they are not selected in Window > Pushwoosh SDK Setup. Select them there to keep them");
	}

	// A previous export could add the package, with the pod it would be a second copy of the iOS SDK
	private static bool RemoveSwiftPackages(string projPath, string[] targets) {
		string text = File.ReadAllText(projPath);
		string stripped = RemoveSwiftPackageProducts(text, targets, SwiftPackageURLs(), null, null, null);
		if (stripped == text)
			return false;
		File.WriteAllText(projPath, stripped);
		return true;
	}

	// PBXProject cannot remove packages, so products of the table are removed from the targets as text before a repeated export.
	// A reference still used by another target keeps its GUID with the new pin and is returned in packages, without a version it is kept as is.
	private static string RemoveSwiftPackageProducts(string text, string[] targets, List<string> urls, string version, Dictionary<string, string> packages, List<string> removedProducts) {
		string[] lines = text.Split('\n');
		Dictionary<string, int> objectEnd = new Dictionary<string, int>();
		Dictionary<string, string> objects = new Dictionary<string, string>();
		for (int i = 0; i < lines.Length; i++) {
			Match match = PbxObjectStart.Match(lines[i]);
			if (!match.Success)
				continue;
			int last = i;
			if (!match.Groups[2].Value.TrimEnd().EndsWith("};")) {
				while (last + 1 < lines.Length && lines[last].TrimEnd() != "\t\t};")
					last++;
			}
			objectEnd[match.Groups[1].Value] = last;
			objects[match.Groups[1].Value] = string.Join("\n", lines, i, last - i + 1);
			i = last;
		}

		string targetsText = "";
		foreach (string target in targets) {
			if (objects.ContainsKey(target))
				targetsText += objects[target];
		}

		Dictionary<string, string> ourPackages = new Dictionary<string, string>();
		foreach (KeyValuePair<string, string> obj in objects) {
			string url = PbxValue(obj.Value, @"repositoryURL = ""?([^"";]+)""?;");
			if (PbxValue(obj.Value, @"isa = (\w+);") == "XCRemoteSwiftPackageReference" && url != null) {
				foreach (string ourUrl in urls) {
					if (NormalizePackageURL(url) == NormalizePackageURL(ourUrl))
						ourPackages[obj.Key] = ourUrl;
				}
			}
		}

		HashSet<string> removed = new HashSet<string>();
		foreach (KeyValuePair<string, string> obj in objects) {
			if (IsTableProduct(obj.Value, ourPackages) && targetsText.Contains(obj.Key)) {
				removed.Add(obj.Key);
				if (removedProducts != null)
					removedProducts.Add(PbxValue(obj.Value, @"productName = ""?([^"";]+)""?;"));
			}
		}
		List<string> buildFiles = new List<string>();
		foreach (KeyValuePair<string, string> obj in objects) {
			string productRef = PbxValue(obj.Value, @"\bproductRef = ([0-9A-F]{24})");
			if (productRef != null && removed.Contains(productRef))
				buildFiles.Add(obj.Key);
		}
		removed.UnionWith(buildFiles);

		HashSet<string> repinned = new HashSet<string>();
		foreach (KeyValuePair<string, string> package in ourPackages) {
			bool used = false;
			foreach (KeyValuePair<string, string> obj in objects) {
				if (!removed.Contains(obj.Key) && PbxValue(obj.Value, @"\bpackage = ([0-9A-F]{24})") == package.Key)
					used = true;
			}
			if (!used) {
				removed.Add(package.Key);
				continue;
			}
			if (version == null)
				continue;
			repinned.Add(package.Key);
			if (!packages.ContainsKey(package.Value))
				packages[package.Value] = package.Key;
		}

		List<string> result = new List<string>();
		for (int i = 0; i < lines.Length; i++) {
			Match match = PbxObjectStart.Match(lines[i]);
			string guid = match.Success ? match.Groups[1].Value : null;
			if (guid != null && removed.Contains(guid)) {
				i = objectEnd[guid];
				continue;
			}
			if (guid != null && repinned.Contains(guid)) {
				result.Add(lines[i]);
				result.Add("\t\t\tisa = XCRemoteSwiftPackageReference;");
				result.Add("\t\t\trepositoryURL = \"" + PbxValue(objects[guid], @"repositoryURL = ""?([^"";]+)""?;") + "\";");
				result.Add("\t\t\trequirement = {");
				result.Add("\t\t\t\tkind = exactVersion;");
				result.Add("\t\t\t\tversion = " + version + ";");
				result.Add("\t\t\t};");
				result.Add("\t\t};");
				i = objectEnd[guid];
				continue;
			}
			Match entry = PbxListEntry.Match(lines[i]);
			if (entry.Success && removed.Contains(entry.Groups[1].Value))
				continue;
			result.Add(lines[i]);
		}
		return string.Join("\n", result.ToArray());
	}

	// Other products of our packages are the client's, they stay
	private static bool IsTableProduct(string obj, Dictionary<string, string> packages) {
		string package = PbxValue(obj, @"\bpackage = ([0-9A-F]{24})");
		if (PbxValue(obj, @"isa = (\w+);") != "XCSwiftPackageProductDependency" || package == null || !packages.ContainsKey(package))
			return false;
		string name = PbxValue(obj, @"productName = ""?([^"";]+)""?;");
		foreach (SwiftPackageProduct product in SwiftPackageProducts) {
			if (product.url == packages[package] && product.name == name)
				return true;
		}
		return false;
	}

	private static string PbxValue(string obj, string pattern) {
		Match match = Regex.Match(obj, pattern);
		return match.Success ? match.Groups[1].Value : null;
	}

	private static string NormalizePackageURL(string url) {
		url = url.Trim().TrimEnd('/').ToLowerInvariant();
		return url.EndsWith(".git") ? url.Substring(0, url.Length - 4) : url;
	}
#endif

	private static void postProcessWP8Build(string pathToBuiltProject) {
		string manifestFilePath = Path.Combine( Path.Combine (pathToBuiltProject, PlayerSettings.productName), "Properties/WMAppManifest.xml");

		if (!File.Exists (manifestFilePath)) {
			UnityEngine.Debug.LogError ("Windows Phone manifest not found: " + manifestFilePath);
			return;
		}

		XmlDocument manifest = new XmlDocument ();
		manifest.Load(manifestFilePath);

		XmlNode capabilities = manifest.SelectSingleNode ("//Capabilities");
		XmlNodeList matchingCapability = manifest.SelectNodes("//Capability[@Name='ID_CAP_IDENTITY_DEVICE']");
		if (matchingCapability.Count == 0) {
			XmlElement newCapability = manifest.CreateElement("Capability");
			newCapability.SetAttribute("Name", "ID_CAP_IDENTITY_DEVICE");
			capabilities.AppendChild(newCapability);
		}

		matchingCapability = manifest.SelectNodes("//Capability[@Name='ID_CAP_PUSH_NOTIFICATION']");
		if (matchingCapability.Count == 0) {
			XmlElement newCapability = manifest.CreateElement("Capability");
			newCapability.SetAttribute("Name", "ID_CAP_PUSH_NOTIFICATION");
			capabilities.AppendChild(newCapability);
		}

		manifest.Save (manifestFilePath);

		UnityEngine.Debug.Log ("Windows Phone manifest successfully patched");
	}
}
