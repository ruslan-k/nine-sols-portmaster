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
                var vil = verStart.Body.GetILProcessor();
                var first = verStart.Body.Instructions[0];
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
}
