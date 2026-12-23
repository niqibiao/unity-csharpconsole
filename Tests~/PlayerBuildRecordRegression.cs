// Run as an Editor REPL submission. Fixtures stay in the consuming project's Temp/.
var recorder = typeof(Zh1Zh1.CSharpConsole.Editor.Compiler.RuntimeREPLCompiler).Assembly.GetType("Zh1Zh1.CSharpConsole.Editor.Compiler.PlayerBuildRecorder");
var flags = System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static;
var readDefines = recorder.GetMethod("ReadPlayerDefines", flags);
var parseLinker = recorder.GetMethod("ParseLinkerArguments", flags);
var findGraph = recorder.GetMethod("FindPlayerGraph", flags);
var readCommandLine = recorder.GetMethod("ReadLinkerCommandLine", flags);
System.Func<System.Reflection.MethodInfo, object[], string> refusal = (method, arguments) =>
{
    try
    {
        method.Invoke(null, arguments);
    }
    catch (System.Reflection.TargetInvocationException e) when (e.InnerException is System.InvalidOperationException)
    {
        return e.InnerException.Message;
    }

    throw new System.Exception(method.Name + " accepted what it should refuse");
};
var root = System.IO.Path.GetFullPath("Temp/CSharpConsole/AgentScratch/build-record-" + System.Guid.NewGuid().ToString("N"));
System.IO.Directory.CreateDirectory(root);

// Defines: the compiler arguments of this target, backend and configuration, however recent another's are.
var engineRoot = System.IO.Path.Combine(root, "Support", "Windows").Replace('\\', '/') + "/";
var engine = engineRoot + "UnityEngine.CoreModule.dll";
System.Action<string, string, string, string, int> addCompiler = (name, path, backend, extra, age) =>
{
    var directory = System.IO.Path.Combine(root, name + ".dag");
    System.IO.Directory.CreateDirectory(directory);
    var rsp = System.IO.Path.Combine(directory, "Assembly-CSharp.rsp");
    System.IO.File.WriteAllText(rsp, "-define:DEVELOPMENT_BUILD\n-define:" + backend + "\n-define:" + extra + "\n-r:\"" + path + "\"\n");
    System.IO.File.SetLastWriteTimeUtc(rsp, System.DateTime.UtcNow.AddMinutes(age));
};
var stagingRoot = System.IO.Path.Combine(root, "Temp", "StagingArea").Replace('\\', '/');
addCompiler("old-windows", engine, "ENABLE_IL2CPP", "EXPECTED_WINDOWS", -10);
addCompiler("new-android", "C:/Player/Android/UnityEngine.CoreModule.dll", "ENABLE_IL2CPP", "WRONG_ANDROID", -1);
addCompiler("new-mono", engine, "ENABLE_MONO", "WRONG_MONO", 0);
var actual = (string)readDefines.Invoke(null, new object[] { root, root, true, engine, engineRoot, stagingRoot, "Il2Cpp", null });
if (!actual.Contains("EXPECTED_WINDOWS") || actual.Contains("WRONG"))
{
    throw new System.Exception("Wrong target/backend: " + actual);
}

var missing = (string)readDefines.Invoke(null, new object[] { root, root, true, "C:/Missing/UnityEngine.CoreModule.dll", "C:/Missing", stagingRoot, "Il2Cpp", null });
if (missing != "")
{
    throw new System.Exception("Missing target fell back to unrelated defines");
}

var release = (string)readDefines.Invoke(null, new object[] { root, root, false, engine, engineRoot, stagingRoot, "Il2Cpp", null });
if (release != "")
{
    throw new System.Exception("Release build accepted Development defines");
}

// With a build callback implementing IPostBuildPlayerScriptDLLs, Unity 2022.3 hands the
// linker engine assemblies staged under this build's StagingArea; the compiler referenced
// player support's. Neither another target outside StagingArea, a sibling directory
// sharing a prefix, nor another engine assembly in player support stands for them.
var stagedEngine = System.IO.Path.Combine(root, "Temp", "StagingArea", "Data", "Managed", "UnityEngine.CoreModule.dll").Replace('\\', '/');
addCompiler("new-sibling-support", engineRoot.TrimEnd('/') + "Old/UnityEngine.CoreModule.dll", "ENABLE_IL2CPP", "WRONG_SIBLING", 1);
addCompiler("new-other-assembly", engineRoot + "UnityEngine.dll", "ENABLE_IL2CPP", "WRONG_ASSEMBLY", 1);
var stagedDefines = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, engineRoot, stagingRoot, "Il2Cpp", null });
if (!stagedDefines.Contains("EXPECTED_WINDOWS") || stagedDefines.Contains("WRONG"))
{
    throw new System.Exception("Wrong target for a staged engine assembly: " + stagedDefines);
}

var unknownSupport = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, "", stagingRoot, "Il2Cpp", null });
if (unknownSupport != "")
{
    throw new System.Exception("Staged engine assembly matched without its player support");
}

var emptyStaging = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, engineRoot, "", "Il2Cpp", null });
if (emptyStaging != "")
{
    throw new System.Exception("Staged engine assembly matched without its staging area");
}

var otherTarget = (string)readDefines.Invoke(null, new object[] { root, root, true, "C:/OtherTarget/UnityEngine.CoreModule.dll", engineRoot, stagingRoot, "Il2Cpp", null });
if (otherTarget != "")
{
    throw new System.Exception("Non-staged other target fell back to player support: " + otherTarget);
}

var siblingStaging = System.IO.Path.Combine(root, "Temp", "StagingAreaOld", "Data", "Managed", "UnityEngine.CoreModule.dll").Replace('\\', '/');
var siblingStagingDefines = (string)readDefines.Invoke(null, new object[] { root, root, true, siblingStaging, engineRoot, stagingRoot, "Il2Cpp", null });
if (siblingStagingDefines != "")
{
    throw new System.Exception("Sibling staging directory matched: " + siblingStagingDefines);
}

// Adding a newer variant inside player support: exact matching still picks the exact
// assembly, while an undistinguished staged copy is refused instead of picking by timestamp.
var variantEngine = engineRoot + "OtherVariant/UnityEngine.CoreModule.dll";
addCompiler("new-variant", variantEngine, "ENABLE_IL2CPP", "WRONG_VARIANT", 2);
var exactWithVariant = (string)readDefines.Invoke(null, new object[] { root, root, true, engine, engineRoot, stagingRoot, "Il2Cpp", null });
if (!exactWithVariant.Contains("EXPECTED_WINDOWS") || exactWithVariant.Contains("WRONG"))
{
    throw new System.Exception("Exact engine match was overridden by newer variant: " + exactWithVariant);
}

if (!refusal(readDefines, new object[] { root, root, true, stagedEngine, engineRoot, stagingRoot, "Il2Cpp", null }).Contains("Ambiguous staged engine assembly"))
{
    throw new System.Exception("Ambiguous staged engine assembly was not refused");
}

// When the staged file and source candidates exist on disk, size + SHA-256 disambiguates
// identical copies and rejects a staged copy that matches neither.
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(engine));
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(variantEngine));
System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(stagedEngine));
var bytesA = new byte[] { 1, 2, 3, 4, 5 };
var bytesB = new byte[] { 9, 8, 7, 6, 5, 4 };
var bytesC = new byte[] { 42, 42, 42, 42, 42 };
System.IO.File.WriteAllBytes(engine, bytesA);
System.IO.File.WriteAllBytes(variantEngine, bytesB);
System.IO.File.WriteAllBytes(stagedEngine, bytesA);
var disambiguated = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, engineRoot, stagingRoot, "Il2Cpp", null });
if (!disambiguated.Contains("EXPECTED_WINDOWS") || disambiguated.Contains("WRONG"))
{
    throw new System.Exception("Staged copy identity did not select matching source: " + disambiguated);
}

// The newer cache references the very same source. Only the selected graph can break the tie.
addCompiler("same-source-stale", engine, "ENABLE_IL2CPP", "CONFLICT_SAME_SOURCE", 3);
var fixtureGraph = System.IO.Path.Combine(root, "selected.dag.json");
System.IO.File.WriteAllText(fixtureGraph, "{\"Nodes\":[{\"Annotation\":\"UnityLinker Player\",\"Action\":\"link\"},"
    + "{\"Annotation\":\"Csc\",\"Action\":\"csc @\\\"old-windows.dag/Assembly-CSharp.rsp\\\"\"}]}");
var graphArgs = new object[] { root, fixtureGraph, null };
readCommandLine.Invoke(null, graphArgs);
foreach (var source in new[] { engine, stagedEngine })
{
    var arguments = new object[] { root, root, true, source, engineRoot, stagingRoot, "Il2Cpp", null };
    if (!refusal(readDefines, arguments).Contains("Ambiguous compiler defines"))
        throw new System.Exception("Same-source conflict was not diagnosed: " + source);
    arguments[7] = graphArgs[2];
    if (!((string)readDefines.Invoke(null, arguments)).Contains("EXPECTED_WINDOWS"))
        throw new System.Exception("Selected graph did not win: " + source);
}
var staleRsp = System.IO.Path.Combine(root, "same-source-stale.dag", "Assembly-CSharp.rsp");
((System.Collections.Generic.HashSet<string>)graphArgs[2]).Add(staleRsp.Replace('\\', '/'));
foreach (var source in new[] { engine, stagedEngine })
{
    if (!refusal(readDefines, new object[] { root, root, true, source, engineRoot, stagingRoot, "Il2Cpp", graphArgs[2] }).Contains("Ambiguous compiler defines"))
        throw new System.Exception("Conflicting responses in the same graph were accepted: " + source);
}
System.IO.File.Move(staleRsp, System.IO.Path.Combine(root, "same-source-stale.dag", "Package.rsp"));
System.IO.File.WriteAllText(staleRsp, "-define:EXPECTED_WINDOWS\n-define:ENABLE_IL2CPP\n-define:DEVELOPMENT_BUILD\n-r:\"" + engine + "\"\n");
foreach (var source in new[] { engine, stagedEngine })
{
    var sameSet = (string)readDefines.Invoke(null, new object[] { root, root, true, source, engineRoot, stagingRoot, "Il2Cpp", null });
    if (!sameSet.Contains("EXPECTED_WINDOWS"))
        throw new System.Exception("Reordered defines or another asmdef interfered: " + source);
}

System.IO.File.WriteAllBytes(stagedEngine, bytesC);
var mismatchedCopy = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, engineRoot, stagingRoot, "Il2Cpp", null });
if (mismatchedCopy != "")
{
    throw new System.Exception("Mismatched staged copy fell back to unrelated variant: " + mismatchedCopy);
}

// If an existing candidate mismatches the staged copy and another candidate file was deleted,
// refuse instead of falling back to the missing variant's rsp.
System.IO.File.Delete(variantEngine);
var mismatchedWithMissingVariant = (string)readDefines.Invoke(null, new object[] { root, root, true, stagedEngine, engineRoot, stagingRoot, "Il2Cpp", null });
if (mismatchedWithMissingVariant != "")
{
    throw new System.Exception("Mismatched staged copy fell back to deleted variant: " + mismatchedWithMissingVariant);
}

// Linker arguments: read from one command line, refused when it is another backend's or writes elsewhere.
var commandLine = "--out=\"Library/Bee/artifacts/WinPlayerBuildProgram/ManagedStripped\" --allowed-assembly=\"" + engine
    + "\" --allowed-assembly=\"C:/Bcl/Il2Cpp/mscorlib.dll\" --dotnetruntime=Il2Cpp";
var linker = (System.ValueTuple<string, string, string>)parseLinker.Invoke(null, new object[] { commandLine, "Il2Cpp" });
if (linker.Item1 != "Library/Bee/artifacts/WinPlayerBuildProgram/ManagedStripped" || linker.Item2 != "C:/Bcl/Il2Cpp/mscorlib.dll" || linker.Item3 != engine)
{
    throw new System.Exception("Wrong linker arguments: " + linker);
}

refusal(parseLinker, new object[] { commandLine, "Mono" });
refusal(parseLinker, new object[] { commandLine.Replace("ManagedStripped", "Managed"), "Il2Cpp" });

// Player graphs: the one this build's configuration names, and none other.
var bee = System.IO.Path.Combine(root, "Library", "Bee");
System.IO.Directory.CreateDirectory(System.IO.Path.Combine(bee, "artifacts", "rsp"));
System.Action<string, string, string, bool, bool, bool, string> addGraph = (name, destination, package, il2cpp, development, install, action) =>
{
    // Sibling sections carry their own DestinationPath-like fields; only the player build configuration counts.
    System.IO.File.WriteAllText(System.IO.Path.Combine(bee, name + "-inputdata.json"),
        "{\"BeeBuildProgramCommon.Data.ConfigurationData\":{\"Development\":" + (!development).ToString().ToLowerInvariant() + "},"
        + "\"PlayerBuildProgramLibrary.Data.PlayerBuildConfig\":{\"DestinationPath\":\"" + destination + "\",\"StagingArea\":\"Temp/StagingArea\","
        + "\"PlayerPackage\":\"" + package + "\",\"UseIl2Cpp\":" + il2cpp.ToString().ToLowerInvariant()
        + ",\"Development\":" + development.ToString().ToLowerInvariant() + ",\"InstallIntoBuildsFolder\":" + install.ToString().ToLowerInvariant()
        + ",\"ManagedAssemblies\":[\"C:/Player/Windows/UnityEngine.CoreModule.dll\"]},"
        + "\"PlayerBuildProgramLibrary.Data.LinkerConfig\":{\"Runtime\":\"il2cpp\"}}");
    System.IO.File.WriteAllText(System.IO.Path.Combine(bee, name + ".dag.json"),
        "{\"Nodes\":[{\"Annotation\":\"CopyFiles Build/x\",\"DisplayName\":\"Copying\",\"Inputs\":[\"a\"],\"ToBuildDependencies\":[1]}"
        + (action == null ? "" : ",{\"Annotation\":\"UnityLinker Library/Bee/artifacts/unitylinker_x.traceevents\",\"Action\":"
            + "\"" + action.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\",\"Inputs\":[\"b\"]}")
        + "]}");
};
var linkerExe = "\"/Tools @2/UnityLinker.exe\"";
System.IO.File.WriteAllText(System.IO.Path.Combine(bee, "artifacts", "rsp", "with space.rsp"), commandLine);
addGraph("PlayerWin", "Build/Win/Game.exe", "Support/Windows", true, true, false, linkerExe + " @\"Library/Bee/artifacts/rsp/with space.rsp\"");
addGraph("PlayerWinMono", "Build/Win/Game.exe", "Support/Windows", false, true, false, linkerExe + " --out=Library/Mono/ManagedStripped --dotnetruntime=Mono");
addGraph("PlayerWinRelease", "Build/Win/Game.exe", "Support/Windows", true, false, false, null);
addGraph("PlayerWinInstalled", "Build/Win/Game.exe", "Support/Windows", true, true, true, null);
addGraph("PlayerAndroid", "Build/Win/Game.exe", "Support/Android", true, true, false, null);
addGraph("PlayerOther", "Build/Other/Game.exe", "Support/Windows", true, true, false, null);
addGraph("PlayerMac", "Build/Mac/Game.app", "Support/Mac", true, true, false, "\"/Tools/UnityLinker\" " + commandLine);

var windows = System.IO.Path.DirectorySeparatorChar == '\\';
var absoluteDestination = System.IO.Path.Combine(root, windows ? "BUILD" : "Build", "Win", "Game.exe").Replace('/', '\\');
var graph = (string)findGraph.Invoke(null, new object[] { root, windows ? engineRoot.ToLowerInvariant() : engineRoot, "Il2Cpp", true, absoluteDestination, false, false, false });
if (System.IO.Path.GetFileName(graph) != "PlayerWin.dag.json")
{
    throw new System.Exception("Wrong player graph: " + graph);
}

var fromResponseFile = (System.ValueTuple<string, string, string>)parseLinker.Invoke(null, new object[] { (string)readCommandLine.Invoke(null, new object[] { root, graph, null }), "Il2Cpp" });
if (fromResponseFile.Item1 != linker.Item1 || fromResponseFile.Item2 != linker.Item2)
{
    throw new System.Exception("Response file not read in place of its reference: " + fromResponseFile);
}

var mono = (string)findGraph.Invoke(null, new object[] { root, engineRoot, "Mono", true, "Build/Win/Game.exe", false, false, false });
if (System.IO.Path.GetFileName(mono) != "PlayerWinMono.dag.json")
{
    throw new System.Exception("Wrong Mono player graph: " + mono);
}

// Unity 6 names the backend instead of UseIl2Cpp, and an Android graph builds the Gradle
// project in Unity's staging directory, so its destination is never the requested APK.
System.Action<string, string, string> addStagedGraph = (name, stage, backend) =>
{
    System.IO.File.WriteAllText(System.IO.Path.Combine(bee, name + "-inputdata.json"),
        "{\"PlayerBuildProgramLibrary.Data.PlayerBuildConfig\":{\"DestinationPath\":\"Library/Bee/Android/Prj/" + stage + "/Gradle\","
        + "\"PlayerPackage\":\"Support/Android6\",\"ScriptingBackend\":\"" + backend + "\",\"Development\":true,\"InstallIntoBuildsFolder\":false}}");
    System.IO.File.WriteAllText(System.IO.Path.Combine(bee, name + ".dag.json"), "{\"Nodes\":[]}");
};
addStagedGraph("PlayerAndroidMono", "Mono2x", "Mono");
addStagedGraph("PlayerAndroidIl2Cpp", "IL2CPP", "IL2CPP");
foreach (var (backend, expected) in new[] { ("Mono", "PlayerAndroidMono.dag.json"), ("Il2Cpp", "PlayerAndroidIl2Cpp.dag.json") })
{
    var staged = (string)findGraph.Invoke(null, new object[] { root, "Support/Android6", backend, true, "Build/Android/Game.apk", false, false, true });
    if (System.IO.Path.GetFileName(staged) != expected)
    {
        throw new System.Exception("Wrong staged " + backend + " player graph: " + staged);
    }
}

refusal(findGraph, new object[] { root, "Support/Android6", "Mono", true, "Build/Android/Game.apk", false, false, false });

// Some platforms (including iOS) put the arguments inline. On macOS, also test
// that an output path without its .app extension still selects the right graph.
var mac = (string)findGraph.Invoke(null, new object[] { root, "Support/Mac", "Il2Cpp", true, "Build/Mac/Game", false, true, false });
var inline = (System.ValueTuple<string, string, string>)parseLinker.Invoke(null, new object[] { (string)readCommandLine.Invoke(null, new object[] { root, mac, null }), "Il2Cpp" });
if (inline.Item1 != linker.Item1 || inline.Item3 != engine)
{
    throw new System.Exception("Inline linker arguments not read: " + inline);
}

refusal(findGraph, new object[] { root, "Support/Mac", "Il2Cpp", true, "Build/Mac/Game", false, false, false });
if (!refusal(findGraph, new object[] { root, engineRoot, "Il2Cpp", true, "Build/Missing/Game.exe", false, false, false }).StartsWith("No player graph"))
{
    throw new System.Exception("Missing graph not reported as missing");
}

refusal(readCommandLine, new object[] { root, System.IO.Path.Combine(bee, "PlayerWinRelease.dag.json"), null });
addGraph("PlayerWinCopy", "Build/Win/Game.exe", "Support/Windows", true, true, false, null);
if (!refusal(findGraph, new object[] { root, engineRoot, "Il2Cpp", true, "Build/Win/Game.exe", false, false, false }).StartsWith("Several player graphs"))
{
    throw new System.Exception("Ambiguous graphs not refused");
}

System.IO.File.WriteAllText(System.IO.Path.Combine(bee, "PlayerOther.dag.json"),
    "{\"Nodes\":[{\"Annotation\":\"UnityLinker a\",\"Action\":\"x\"},{\"Annotation\":\"UnityLinker b\",\"Action\":\"y\"}]}");
refusal(readCommandLine, new object[] { root, System.IO.Path.Combine(bee, "PlayerOther.dag.json"), null });

addGraph("PlayerMissingRsp", "Build/MissingRsp/Game.exe", "Support/Windows", true, true, false, linkerExe + " @missing.rsp");
if (!refusal(readCommandLine, new object[] { root, System.IO.Path.Combine(bee, "PlayerMissingRsp.dag.json"), null }).Contains("missing.rsp"))
{
    throw new System.Exception("Missing response file was not identified");
}

"PASS: defines selection, linker arguments, player graph matching, response-file and inline arguments, and refusals"
