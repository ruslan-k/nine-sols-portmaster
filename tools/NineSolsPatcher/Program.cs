using System;
using System.IO;
using System.Linq;
using Mono.Cecil;
using Mono.Cecil.Cil;

namespace NineSolsPatcher;

internal static class Program
{
    private static int Main(string[] args)
    {
        if (args.Length < 1)
        {
            Console.Error.WriteLine("Usage: NineSolsPatcher <ManagedDir>");
            return 1;
        }

        string managedDir = Path.GetFullPath(args[0]);
        if (!Directory.Exists(managedDir))
        {
            Console.Error.WriteLine($"Managed directory not found: {managedDir}");
            return 1;
        }

        PatchWwiseApi(managedDir);
        PatchAssemblyCSharp(managedDir);
        PatchPostProcessing(managedDir);
        PatchInControl(managedDir);
        return 0;
    }

    private static AssemblyDefinition ReadAssembly(string path, string managedDir)
    {
        var resolver = new DefaultAssemblyResolver();
        resolver.AddSearchDirectory(managedDir);
        return AssemblyDefinition.ReadAssembly(path, new ReaderParameters
        {
            AssemblyResolver = resolver,
            ReadWrite = false,
            InMemory = true,
        });
    }

    private static void SaveAssembly(AssemblyDefinition asm, string path)
    {
        string tmp = path + ".tmp";
        asm.Write(tmp);
        File.Move(tmp, path, overwrite: true);
    }

    /// <summary>
    /// Guard Wwise SWIG sub-struct CopyTo(T settings) methods against null pointers returned by
    /// ua_host's generic SWIG trampoline when sub-struct getters return IntPtr.Zero.
    /// Without this guard, AkWwiseInitializationSettings.InitializeSoundEngine() throws
    /// NullReferenceException before AkSoundEngine.Init() and LoadInitBank() can run.
    /// </summary>
    private static void PatchWwiseApi(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "AK.Wwise.Unity.API.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[NineSolsPatcher] Skipping Wwise patch (missing {dllPath})");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        int patched = 0;

        static void CollectTypes(IEnumerable<TypeDefinition> types, List<TypeDefinition> outList)
        {
            foreach (var t in types)
            {
                outList.Add(t);
                if (t.HasNestedTypes)
                    CollectTypes(t.NestedTypes, outList);
            }
        }

        var allTypes = new List<TypeDefinition>();
        CollectTypes(asm.MainModule.Types, allTypes);

        foreach (var type in allTypes)
        {
            if (!type.FullName.StartsWith("Ak", StringComparison.Ordinal))
                continue;

            foreach (var m in type.Methods.Where(m =>
                         m.Name == "CopyTo" &&
                         m.HasBody &&
                         !m.IsStatic &&
                         m.Parameters.Count == 1 &&
                         !m.Parameters[0].ParameterType.IsValueType))
            {
                var il = m.Body.GetILProcessor();
                var first = m.Body.Instructions[0];
                // Idempotency check: skip if already starts with ldarg.1 / brtrue / ret
                if (m.Body.Instructions.Count >= 3 &&
                    m.Body.Instructions[0].OpCode == OpCodes.Ldarg_1 &&
                    (m.Body.Instructions[1].OpCode == OpCodes.Brtrue || m.Body.Instructions[1].OpCode == OpCodes.Brtrue_S) &&
                    m.Body.Instructions[2].OpCode == OpCodes.Ret)
                {
                    continue;
                }

                var ldarg = il.Create(OpCodes.Ldarg_1);
                var brtrue = il.Create(OpCodes.Brtrue, first);
                var ret = il.Create(OpCodes.Ret);
                il.InsertBefore(first, ldarg);
                il.InsertBefore(first, brtrue);
                il.InsertBefore(first, ret);
                patched++;
            }
        }

        SaveAssembly(asm, dllPath);
        Console.WriteLine($"[NineSolsPatcher] Patched {patched} Wwise CopyTo() null-guards in AK.Wwise.Unity.API.dll");
    }

    /// <summary>
    /// Keep QualityRotateSelector.GetDefaultGPULevel() at level 2 (globalTextureMipmapLimit = 0).
    /// Because textures are already pre-scaled 0.5x to native ASTC 6x6 offline, letting the game
    /// auto-detect level 1 on &lt;1080p render sizes / &lt;4GB VRAM would halve mipmaps a second time
    /// to 0.25x resolution.
    /// </summary>
    private static void PatchAssemblyCSharp(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "Assembly-CSharp.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[NineSolsPatcher] Skipping Assembly-CSharp patch (missing {dllPath})");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        var type = asm.MainModule.GetType("RCGUI.QualityRotateSelector");
        if (type == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: RCGUI.QualityRotateSelector not found");
            return;
        }

        var method = type.Methods.FirstOrDefault(m => m.Name == "GetDefaultGPULevel" && m.HasBody);
        if (method == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: GetDefaultGPULevel not found");
            return;
        }

        method.Body.Variables.Clear();
        method.Body.ExceptionHandlers.Clear();
        var il = method.Body.GetILProcessor();
        il.Clear();
        il.Emit(OpCodes.Ldc_I4_2);
        il.Emit(OpCodes.Ret);
        Console.WriteLine("[NineSolsPatcher] Patched RCGUI.QualityRotateSelector.GetDefaultGPULevel() -> 2 in Assembly-CSharp.dll");

        // Hide the top-right beta/staging VersionText watermark (IsAlwaysShow == false) just like
        // retail Steam does when SteamApps.GetCurrentBetaName() returns false, and skip Unity
        // Analytics initialization.
        var verType = asm.MainModule.GetType("VersionText");
        var verStart = verType?.Methods.FirstOrDefault(m => m.Name == "Start" && m.HasBody);
        var isAlwaysShowField = verType?.Fields.FirstOrDefault(f => f.Name == "IsAlwaysShow");
        if (verStart != null && isAlwaysShowField != null)
        {
            var getGoRef = verStart.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .FirstOrDefault(mr => mr != null && mr.Name == "get_gameObject");
            var setActiveRef = verStart.Body.Instructions
                .Select(i => i.Operand as MethodReference)
                .FirstOrDefault(mr => mr != null && mr.Name == "SetActive");
            if (getGoRef != null && setActiveRef != null)
            {
                var first = verStart.Body.Instructions[0];
                bool alreadyPatched = verStart.Body.Instructions.Count >= 8 &&
                    verStart.Body.Instructions[0].OpCode == OpCodes.Ldarg_0 &&
                    verStart.Body.Instructions[1].OpCode == OpCodes.Ldfld &&
                    verStart.Body.Instructions[1].Operand is FieldReference fref &&
                    fref.Name == "IsAlwaysShow" &&
                    (verStart.Body.Instructions[2].OpCode == OpCodes.Brtrue || verStart.Body.Instructions[2].OpCode == OpCodes.Brtrue_S);
                if (!alreadyPatched)
                {
                    var vil = verStart.Body.GetILProcessor();
                    // if (!this.IsAlwaysShow) { this.gameObject.SetActive(false); return; }
                    vil.InsertBefore(first, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(first, vil.Create(OpCodes.Ldfld, isAlwaysShowField));
                    vil.InsertBefore(first, vil.Create(OpCodes.Brtrue, first));
                    vil.InsertBefore(first, vil.Create(OpCodes.Ldarg_0));
                    vil.InsertBefore(first, vil.Create(OpCodes.Call, getGoRef));
                    vil.InsertBefore(first, vil.Create(OpCodes.Ldc_I4_0));
                    vil.InsertBefore(first, vil.Create(OpCodes.Callvirt, setActiveRef));
                    vil.InsertBefore(first, vil.Create(OpCodes.Ret));
                    Console.WriteLine("[NineSolsPatcher] Patched VersionText.Start() to hide top-right beta watermark in Assembly-CSharp.dll");
                }
                else
                {
                    Console.WriteLine("[NineSolsPatcher] VersionText.Start() already patched");
                }
            }
            else
            {
                Console.Error.WriteLine("[NineSolsPatcher] Warning: VersionText get_gameObject/SetActive refs not found");
            }
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: VersionText.Start() or IsAlwaysShow not found");
        }

        SaveAssembly(asm, dllPath);
    }

    /// <summary>
    /// Force Unity Post-Processing v2 BloomRenderer to use Unity's official mobile-optimized
    /// fastMode (4-tap Prefilter4/Downsample4/UpsampleBox + BLOOM_LOW) instead of 13-tap desktop
    /// tent bloom, substantially cutting Mali-G52 fragment load while preserving bloom visuals.
    /// </summary>
    private static void PatchPostProcessing(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "Unity.Postprocessing.Runtime.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[NineSolsPatcher] Skipping PostProcessing patch (missing {dllPath})");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        var rendererType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.BloomRenderer");
        var renderMethod = rendererType?.Methods.FirstOrDefault(m => m.Name == "Render" && m.HasBody);
        if (renderMethod == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: BloomRenderer.Render not found");
            return;
        }

        var instrs = renderMethod.Body.Instructions;
        int replaced = 0;
        for (int i = 2; i < instrs.Count - 1; i++)
        {
            if (instrs[i].OpCode == OpCodes.Ldfld &&
                instrs[i].Operand is FieldReference fr &&
                fr.Name == "fastMode" &&
                instrs[i + 1].OpCode == OpCodes.Call &&
                instrs[i + 1].Operand is MethodReference mr &&
                mr.Name == "op_Implicit" &&
                instrs[i - 2].OpCode == OpCodes.Ldarg_0 &&
                instrs[i - 1].OpCode == OpCodes.Call)
            {
                // Replace `this.get_settings().fastMode (bool)` with `true` while preserving branch targets
                instrs[i - 2].OpCode = OpCodes.Ldc_I4_1;
                instrs[i - 2].Operand = null;
                instrs[i - 1].OpCode = OpCodes.Nop;
                instrs[i - 1].Operand = null;
                instrs[i].OpCode = OpCodes.Nop;
                instrs[i].Operand = null;
                instrs[i + 1].OpCode = OpCodes.Nop;
                instrs[i + 1].Operand = null;
                replaced++;
            }
        }

        if (replaced == 0)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: BloomRenderer.Render fastMode pattern not found");
            return;
        }

        SaveAssembly(asm, dllPath);
        Console.WriteLine($"[NineSolsPatcher] Enabled mobile fastMode Bloom ({replaced} sites) in Unity.Postprocessing.Runtime.dll");
    }

    /// <summary>
    /// Fix InControl.dll for Windows-compiled builds running on the Android ARM64 player:
    /// 1) InControl.Utility.GetPlatformName(bool) is compiled under #if UNITY_STANDALONE_WIN to
    ///    always return GetWindowsVersion() ("Windows ..."), causing UnityInputDeviceManager to
    ///    skip all Android profiles and match XboxOneWinUnityProfile instead (whose Windows
    ///    DirectInput axis/button indices break D-Pad Up/Down/Left/Right, Right Stick, Start/Menu,
    ///    and Select/View on Android). Patch it to read UnityEngine.SystemInfo.operatingSystem.
    /// 2) XboxOneBluetoothAndroidUnityProfile maps Left/Right Trigger to Analog 12/11 (a Bluetooth
    ///    driver quirk), whereas ua_host exposes standard Android AXIS_LTRIGGER/AXIS_RTRIGGER at
    ///    Analog 6/7 (matching Xbox360AndroidUnityProfile). Patch them to Analog 6 and Analog 7.
    /// 3) Disable InControl.UnityKeyboardProvider (GetKeyIsPressed/AnyKeyIsPressed -> false) so
    ///    Unity Android's built-in gamepad-to-keyboard key synthesis (KEYCODE_BUTTON_L1 ->
    ///    KeyCode.LeftShift = Dodge/Slide, R1 -> RightShift, L2/R2 -> LeftAlt/RightAlt, Start ->
    ///    Return) never triggers keyboard bindings (e.g. LB both parrying and sliding) or flickers
    ///    prompts to keyboard glyphs on handhelds.
    /// </summary>
    private static void PatchInControl(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "InControl.dll");
        if (!File.Exists(dllPath))
        {
            Console.WriteLine($"[NineSolsPatcher] Skipping InControl patch (missing {dllPath})");
            return;
        }

        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        if (!File.Exists(corePath))
        {
            Console.Error.WriteLine($"[NineSolsPatcher] Warning: UnityEngine.CoreModule.dll not found in {managedDir}");
            return;
        }

        using var coreAsm = ReadAssembly(corePath, managedDir);
        var sysInfoType = coreAsm.MainModule.GetType("UnityEngine.SystemInfo");
        var getOsDef = sysInfoType?.Methods.FirstOrDefault(m => m.Name == "get_operatingSystem" && m.Parameters.Count == 0);
        if (getOsDef == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: UnityEngine.SystemInfo.get_operatingSystem not found");
            return;
        }

        using var asm = ReadAssembly(dllPath, managedDir);
        bool modified = false;

        // 1. Utility.GetPlatformName(bool upperCase): GetWindowsVersion() -> SystemInfo.operatingSystem
        var utilType = asm.MainModule.GetType("InControl.Utility");
        var getPlat = utilType?.Methods.FirstOrDefault(m =>
            m.Name == "GetPlatformName" && m.HasBody && m.Parameters.Count == 1);
        if (getPlat != null)
        {
            var getOsRef = asm.MainModule.ImportReference(getOsDef);
            int callsPatched = 0;
            bool alreadyPatched = false;
            foreach (var ins in getPlat.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Call && ins.Operand is MethodReference mr)
                {
                    if (mr.Name == "GetWindowsVersion")
                    {
                        ins.Operand = getOsRef;
                        callsPatched++;
                        modified = true;
                    }
                    else if (mr.Name == "get_operatingSystem")
                    {
                        alreadyPatched = true;
                    }
                }
            }
            if (callsPatched > 0)
                Console.WriteLine($"[NineSolsPatcher] Patched InControl.Utility.GetPlatformName() -> SystemInfo.operatingSystem ({callsPatched} site)");
            else if (alreadyPatched)
                Console.WriteLine("[NineSolsPatcher] InControl.Utility.GetPlatformName() already uses SystemInfo.operatingSystem");
            else
                Console.Error.WriteLine("[NineSolsPatcher] Warning: GetWindowsVersion() call not found in InControl.Utility.GetPlatformName()");
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: InControl.Utility.GetPlatformName not found");
        }

        // 2. XboxOneBluetoothAndroidUnityProfile.Define(): Left Trigger Analog(12)->Analog(6), Right Trigger Analog(11)->Analog(7)
        var xbType = asm.MainModule.GetType("InControl.UnityDeviceProfiles.XboxOneBluetoothAndroidUnityProfile");
        var xbDefine = xbType?.Methods.FirstOrDefault(m => m.Name == "Define" && m.HasBody);
        if (xbDefine != null)
        {
            var instrs = xbDefine.Body.Instructions;
            int trigPatched = 0;
            int trigAlready = 0;
            for (int i = 0; i < instrs.Count; i++)
            {
                if (instrs[i].OpCode == OpCodes.Ldstr && instrs[i].Operand is string label &&
                    (label == "Left Trigger" || label == "Right Trigger"))
                {
                    int wantAxis = label == "Left Trigger" ? 6 : 7;
                    for (int j = i + 1; j < Math.Min(i + 12, instrs.Count - 1); j++)
                    {
                        if (instrs[j + 1].OpCode == OpCodes.Call &&
                            instrs[j + 1].Operand is MethodReference mr &&
                            mr.Name == "Analog")
                        {
                            int curAxis = GetLdcI4Value(instrs[j]);
                            if (curAxis == wantAxis)
                            {
                                trigAlready++;
                            }
                            else if (curAxis >= 0)
                            {
                                SetLdcI4Value(instrs[j], wantAxis);
                                trigPatched++;
                                modified = true;
                            }
                            break;
                        }
                    }
                }
            }
            if (trigPatched > 0)
                Console.WriteLine($"[NineSolsPatcher] Patched XboxOneBluetoothAndroidUnityProfile triggers ({trigPatched} axes -> Analog 6/7) in InControl.dll");
            else if (trigAlready == 2)
                Console.WriteLine("[NineSolsPatcher] XboxOneBluetoothAndroidUnityProfile triggers already mapped to Analog 6/7");
            else
                Console.Error.WriteLine("[NineSolsPatcher] Warning: XboxOneBluetoothAndroidUnityProfile trigger mappings not found");
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: XboxOneBluetoothAndroidUnityProfile.Define not found");
        }

        // 3. UnityKeyboardProvider: disable phantom keyboard polling (Android maps L1->LeftShift=Dodge, Start->Return, etc.)
        var kbType = asm.MainModule.GetType("InControl.UnityKeyboardProvider");
        if (kbType != null)
        {
            int kbPatched = 0;
            int kbAlready = 0;
            foreach (string mname in new[] { "GetKeyIsPressed", "AnyKeyIsPressed" })
            {
                var km = kbType.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (km == null) continue;
                if (km.Body.Instructions.Count == 2 &&
                    km.Body.Instructions[0].OpCode == OpCodes.Ldc_I4_0 &&
                    km.Body.Instructions[1].OpCode == OpCodes.Ret)
                {
                    kbAlready++;
                    continue;
                }
                km.Body.Variables.Clear();
                km.Body.ExceptionHandlers.Clear();
                var kil = km.Body.GetILProcessor();
                kil.Clear();
                kil.Emit(OpCodes.Ldc_I4_0);
                kil.Emit(OpCodes.Ret);
                kbPatched++;
                modified = true;
            }
            if (kbPatched > 0)
                Console.WriteLine($"[NineSolsPatcher] Disabled InControl.UnityKeyboardProvider ({kbPatched} methods -> false) in InControl.dll");
            else if (kbAlready == 2)
                Console.WriteLine("[NineSolsPatcher] InControl.UnityKeyboardProvider already disabled");
            else
                Console.Error.WriteLine("[NineSolsPatcher] Warning: UnityKeyboardProvider methods not found");
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: InControl.UnityKeyboardProvider not found");
        }

        if (modified)
            SaveAssembly(asm, dllPath);
    }

    private static int GetLdcI4Value(Instruction ins)
    {
        if (ins.OpCode == OpCodes.Ldc_I4_0) return 0;
        if (ins.OpCode == OpCodes.Ldc_I4_1) return 1;
        if (ins.OpCode == OpCodes.Ldc_I4_2) return 2;
        if (ins.OpCode == OpCodes.Ldc_I4_3) return 3;
        if (ins.OpCode == OpCodes.Ldc_I4_4) return 4;
        if (ins.OpCode == OpCodes.Ldc_I4_5) return 5;
        if (ins.OpCode == OpCodes.Ldc_I4_6) return 6;
        if (ins.OpCode == OpCodes.Ldc_I4_7) return 7;
        if (ins.OpCode == OpCodes.Ldc_I4_8) return 8;
        if (ins.OpCode == OpCodes.Ldc_I4_S && ins.Operand is sbyte sb) return sb;
        if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int iv) return iv;
        return -1;
    }

    private static void SetLdcI4Value(Instruction ins, int val)
    {
        ins.Operand = null;
        switch (val)
        {
            case 6: ins.OpCode = OpCodes.Ldc_I4_6; break;
            case 7: ins.OpCode = OpCodes.Ldc_I4_7; break;
            default: ins.OpCode = OpCodes.Ldc_I4_S; ins.Operand = (sbyte)val; break;
        }
    }
}
