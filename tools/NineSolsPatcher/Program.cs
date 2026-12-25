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
        PatchRcgMakerCore(managedDir);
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
    /// Fix two physics/pooling bugs in rcg.rcgmakercore.Runtime.dll:
    /// 1) PoolObject.OverrideTransformSetting(): callers such as RandomEmitPoolObj.EmitObj() pass
    ///    default(Quaternion) = (0,0,0,0); normalize all-zero quaternions to Quaternion.identity.
    /// 2) TransformResetter.EnterLevelReset(): with Physics2D.autoSyncTransforms == false, resetting
    ///    Transform.localPosition/localRotation on dynamic BoxRoot crates without zeroing velocity/
    ///    angularVelocity and syncing Rigidbody2D.position/rotation leaves residual momentum and
    ///    unsynced Box2D poses across culling/level resets.
    /// </summary>
    private static void PatchRcgMakerCore(string managedDir)
    {
        string dllPath = Path.Combine(managedDir, "rcg.rcgmakercore.Runtime.dll");
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        string physPath = Path.Combine(managedDir, "UnityEngine.Physics2DModule.dll");
        if (!File.Exists(dllPath) || !File.Exists(corePath) || !File.Exists(physPath))
        {
            Console.WriteLine($"[NineSolsPatcher] Skipping RcgMakerCore patch (missing dll in {managedDir})");
            return;
        }

        using var coreAsm = ReadAssembly(corePath, managedDir);
        using var physAsm = ReadAssembly(physPath, managedDir);
        using var asm = ReadAssembly(dllPath, managedDir);
        bool modified = false;

        var quatType = coreAsm.MainModule.GetType("UnityEngine.Quaternion");
        var v2Type = coreAsm.MainModule.GetType("UnityEngine.Vector2");
        var v3Type = coreAsm.MainModule.GetType("UnityEngine.Vector3");
        var goCoreType = coreAsm.MainModule.GetType("UnityEngine.GameObject");
        var trCoreType = coreAsm.MainModule.GetType("UnityEngine.Transform");
        var compType = coreAsm.MainModule.GetType("UnityEngine.Component");
        var objType = coreAsm.MainModule.GetType("UnityEngine.Object");
        var rbType = physAsm.MainModule.GetType("UnityEngine.Rigidbody2D");

        // 1. PoolObject.OverrideTransformSetting: guard default(Quaternion) (0,0,0,0) -> Quaternion.identity
        var poolObjType = asm.MainModule.GetType("PoolObject");
        var overrideTr = poolObjType?.Methods.FirstOrDefault(m =>
            m.Name == "OverrideTransformSetting" && m.HasBody && m.Parameters.Count == 4);
        var qIdentityDef = quatType?.Methods.FirstOrDefault(m => m.Name == "get_identity" && m.Parameters.Count == 0);
        var qXDef = quatType?.Fields.FirstOrDefault(f => f.Name == "x");
        var qYDef = quatType?.Fields.FirstOrDefault(f => f.Name == "y");
        var qZDef = quatType?.Fields.FirstOrDefault(f => f.Name == "z");
        var qWDef = quatType?.Fields.FirstOrDefault(f => f.Name == "w");
        if (overrideTr != null && qIdentityDef != null && qXDef != null && qYDef != null && qZDef != null && qWDef != null)
        {
            var first = overrideTr.Body.Instructions[0];
            if (first.OpCode != OpCodes.Ldarga_S && first.OpCode != OpCodes.Ldarga)
            {
                var rotParam = overrideTr.Parameters[1];
                var qIdentityRef = asm.MainModule.ImportReference(qIdentityDef);
                var qXRef = asm.MainModule.ImportReference(qXDef);
                var qYRef = asm.MainModule.ImportReference(qYDef);
                var qZRef = asm.MainModule.ImportReference(qZDef);
                var qWRef = asm.MainModule.ImportReference(qWDef);
                var pil = overrideTr.Body.GetILProcessor();

                foreach (var qField in new[] { qXRef, qYRef, qZRef, qWRef })
                {
                    pil.InsertBefore(first, pil.Create(OpCodes.Ldarga_S, rotParam));
                    pil.InsertBefore(first, pil.Create(OpCodes.Ldfld, qField));
                    pil.InsertBefore(first, pil.Create(OpCodes.Ldc_R4, 0f));
                    pil.InsertBefore(first, pil.Create(OpCodes.Bne_Un, first));
                }
                pil.InsertBefore(first, pil.Create(OpCodes.Call, qIdentityRef));
                pil.InsertBefore(first, pil.Create(OpCodes.Starg_S, rotParam));
                modified = true;
                Console.WriteLine("[NineSolsPatcher] Patched PoolObject.OverrideTransformSetting() zero-Quaternion guard in rcg.rcgmakercore.Runtime.dll");
            }
        }

        // 2. TransformResetter.EnterLevelReset: zero Rigidbody2D velocity/angularVelocity & sync pose
        var trResetterType = asm.MainModule.GetType("TransformResetter");
        var enterReset = trResetterType?.Methods.FirstOrDefault(m => m.Name == "EnterLevelReset" && m.HasBody);
        var rbField = trResetterType?.Fields.FirstOrDefault(f => f.Name == "rigidbody2D");
        if (trResetterType != null && enterReset != null && rbField != null &&
            !trResetterType.Methods.Any(m => m.Name == "SyncResetRigidbody"))
        {
            var objImplicitDef = objType?.Methods.FirstOrDefault(m => m.Name == "op_Implicit" && m.Parameters.Count == 1);
            var compGetTrDef = compType?.Methods.FirstOrDefault(m => m.Name == "get_transform" && m.Parameters.Count == 0);
            var trGetPosDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "get_position" && m.Parameters.Count == 0);
            var trGetEulerDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "get_eulerAngles" && m.Parameters.Count == 0);
            var v2ZeroDef = v2Type?.Methods.FirstOrDefault(m => m.Name == "get_zero" && m.Parameters.Count == 0);
            var v2FromV3Def = v2Type?.Methods.FirstOrDefault(m =>
                m.Name == "op_Implicit" && m.Parameters.Count == 1 &&
                m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3");
            var v3ZDef = v3Type?.Fields.FirstOrDefault(f => f.Name == "z");
            var rbGetBodyTypeDef = rbType?.Methods.FirstOrDefault(m => m.Name == "get_bodyType" && m.Parameters.Count == 0);
            var rbSetVelDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_velocity" && m.Parameters.Count == 1);
            var rbSetAngVelDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_angularVelocity" && m.Parameters.Count == 1);
            var rbSetPosDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_position" && m.Parameters.Count == 1);
            var rbSetRotDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_rotation" && m.Parameters.Count == 1);

            if (objImplicitDef != null && compGetTrDef != null && trGetPosDef != null && trGetEulerDef != null &&
                v2ZeroDef != null && v2FromV3Def != null && v3ZDef != null && rbGetBodyTypeDef != null &&
                rbSetVelDef != null && rbSetAngVelDef != null && rbSetPosDef != null && rbSetRotDef != null)
            {
                var syncHelper = new MethodDefinition(
                    "SyncResetRigidbody",
                    MethodAttributes.Assembly | MethodAttributes.Static | MethodAttributes.HideBySig,
                    asm.MainModule.TypeSystem.Void);
                syncHelper.Parameters.Add(new ParameterDefinition("rb", ParameterAttributes.None, asm.MainModule.ImportReference(rbType)));
                syncHelper.Parameters.Add(new ParameterDefinition("tr", ParameterAttributes.None, asm.MainModule.ImportReference(trCoreType)));
                syncHelper.Body.InitLocals = true;
                syncHelper.Body.Variables.Add(new VariableDefinition(asm.MainModule.ImportReference(v3Type))); // loc.0: euler

                var hil = syncHelper.Body.GetILProcessor();
                var lRet = hil.Create(OpCodes.Ret);
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Call, asm.MainModule.ImportReference(objImplicitDef)));
                hil.Append(hil.Create(OpCodes.Brfalse, lRet));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(rbGetBodyTypeDef)));
                hil.Append(hil.Create(OpCodes.Ldc_I4_2)); // RigidbodyType2D.Static
                hil.Append(hil.Create(OpCodes.Beq, lRet));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Call, asm.MainModule.ImportReference(v2ZeroDef)));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(rbSetVelDef)));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldc_R4, 0f));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(rbSetAngVelDef)));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldarg_1));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(trGetPosDef)));
                hil.Append(hil.Create(OpCodes.Call, asm.MainModule.ImportReference(v2FromV3Def)));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(rbSetPosDef)));
                hil.Append(hil.Create(OpCodes.Ldarg_1));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(trGetEulerDef)));
                hil.Append(hil.Create(OpCodes.Stloc_0));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldloc_0));
                hil.Append(hil.Create(OpCodes.Ldfld, asm.MainModule.ImportReference(v3ZDef)));
                hil.Append(hil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(rbSetRotDef)));
                hil.Append(lRet);
                trResetterType.Methods.Add(syncHelper);

                var setScaleIns = enterReset.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference mr && mr.Name == "set_localScale");
                if (setScaleIns?.Next != null)
                {
                    var afterScale = setScaleIns.Next;
                    var eil = enterReset.Body.GetILProcessor();
                    eil.InsertBefore(afterScale, eil.Create(OpCodes.Ldarg_0));
                    eil.InsertBefore(afterScale, eil.Create(OpCodes.Ldfld, rbField));
                    eil.InsertBefore(afterScale, eil.Create(OpCodes.Ldarg_0));
                    eil.InsertBefore(afterScale, eil.Create(OpCodes.Call, asm.MainModule.ImportReference(compGetTrDef)));
                    eil.InsertBefore(afterScale, eil.Create(OpCodes.Call, syncHelper));
                    modified = true;
                    Console.WriteLine("[NineSolsPatcher] Patched TransformResetter.EnterLevelReset() Rigidbody2D reset/sync in rcg.rcgmakercore.Runtime.dll");
                }

                // 3. PoolObject.TransformReset(): also sync any root Rigidbody2D when active (UseSceneAsPool / level reset)
                var poTrReset = poolObjType?.Methods.FirstOrDefault(m => m.Name == "TransformReset" && m.HasBody);
                var compGetGoDef = compType?.Methods.FirstOrDefault(m => m.Name == "get_gameObject" && m.Parameters.Count == 0);
                var goActiveHierDef = goCoreType?.Methods.FirstOrDefault(m => m.Name == "get_activeInHierarchy" && m.Parameters.Count == 0);
                var compGetCompGenericDef = compType?.Methods.FirstOrDefault(m =>
                    m.Name == "GetComponent" && m.HasGenericParameters && m.GenericParameters.Count == 1 && m.Parameters.Count == 0);
                var poSetScale = poTrReset?.Body.Instructions.FirstOrDefault(i =>
                    i.Operand is MethodReference mr && mr.Name == "set_localScale");
                if (poTrReset != null && compGetGoDef != null && goActiveHierDef != null &&
                    compGetCompGenericDef != null && poSetScale?.Next != null)
                {
                    var getRbInst = new GenericInstanceMethod(asm.MainModule.ImportReference(compGetCompGenericDef));
                    getRbInst.GenericArguments.Add(asm.MainModule.ImportReference(rbType));
                    var afterPoScale = poSetScale.Next;
                    var poil = poTrReset.Body.GetILProcessor();
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Ldarg_0));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Call, asm.MainModule.ImportReference(compGetGoDef)));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Callvirt, asm.MainModule.ImportReference(goActiveHierDef)));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Brfalse, afterPoScale));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Ldarg_0));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Call, getRbInst));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Ldarg_0));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Call, asm.MainModule.ImportReference(compGetTrDef)));
                    poil.InsertBefore(afterPoScale, poil.Create(OpCodes.Call, syncHelper));
                    modified = true;
                    Console.WriteLine("[NineSolsPatcher] Patched PoolObject.TransformReset() active Rigidbody2D sync in rcg.rcgmakercore.Runtime.dll");
                }
            }
        }

        if (modified)
            SaveAssembly(asm, dllPath);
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

        // Lower ResolutionSetting's hardcoded 1024x576 minimum floor to 640x360 so 16:9 handheld
        // render sizes like 960x540 (exact 0.5x integer scale of 1920x1080) are accepted without
        // ValidateResolution() forcing Screen.SetResolution(1024, 576).
        var resType = asm.MainModule.GetType("ResolutionSetting");
        if (resType != null)
        {
            int resPatched = 0;
            foreach (string mname in new[] { "ValidateResolution", "CheckResolutionImplementation" })
            {
                var rm = resType.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                if (rm == null) continue;
                foreach (var ins in rm.Body.Instructions)
                {
                    if (ins.OpCode == OpCodes.Ldc_I4 && ins.Operand is int iv)
                    {
                        if (iv == 1024) { ins.Operand = 640; resPatched++; }
                        else if (iv == 576) { ins.Operand = 360; resPatched++; }
                    }
                }
            }
            if (resPatched > 0)
                Console.WriteLine($"[NineSolsPatcher] Lowered ResolutionSetting minimum floor to 640x360 ({resPatched} constants) in Assembly-CSharp.dll");
            else
                Console.WriteLine("[NineSolsPatcher] ResolutionSetting minimum floor already lowered");

            // Ensure CheckResolutionSetting() and InitImplement() always honor ua_host's native
            // UA_RENDER_SIZE window (Display.main.systemWidth x systemHeight) at their exit so
            // InitImplement()'s hardcoded desktop list[0] (1024x576) and stale PlayerPrefs never
            // force Unity Android into 1024x576 software scaling.
            string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
            if (File.Exists(corePath))
            {
                using var coreAsm = ReadAssembly(corePath, managedDir);
                var dispType = coreAsm.MainModule.GetType("UnityEngine.Display");
                var scrType = coreAsm.MainModule.GetType("UnityEngine.Screen");
                var getMain = dispType?.Methods.FirstOrDefault(m => m.Name == "get_main");
                var getSysW = dispType?.Methods.FirstOrDefault(m => m.Name == "get_systemWidth");
                var getSysH = dispType?.Methods.FirstOrDefault(m => m.Name == "get_systemHeight");
                var setRes = scrType?.Methods.FirstOrDefault(m =>
                    m.Name == "SetResolution" && m.Parameters.Count == 3 &&
                    m.Parameters[2].ParameterType.FullName == "System.Boolean");
                if (getMain != null && getSysW != null && getSysH != null && setRes != null)
                {
                    var getMainRef = asm.MainModule.ImportReference(getMain);
                    var getSysWRef = asm.MainModule.ImportReference(getSysW);
                    var getSysHRef = asm.MainModule.ImportReference(getSysH);
                    var setResRef = asm.MainModule.ImportReference(setRes);

                    foreach (string mname in new[] { "CheckResolutionSetting", "InitImplement", "ValidateResolution", "OnChanged", "RestoreFlagOrPref" })
                    {
                        var rm = resType.Methods.FirstOrDefault(m => m.Name == mname && m.HasBody);
                        if (rm == null) continue;
                        if (rm.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_systemWidth"))
                            continue;
                        var ril = rm.Body.GetILProcessor();
                        if (mname != "InitImplement")
                        {
                            rm.Body.Variables.Clear();
                            rm.Body.ExceptionHandlers.Clear();
                            ril.Clear();
                            ril.Emit(OpCodes.Call, getMainRef);
                            ril.Emit(OpCodes.Callvirt, getSysWRef);
                            ril.Emit(OpCodes.Call, getMainRef);
                            ril.Emit(OpCodes.Callvirt, getSysHRef);
                            ril.Emit(OpCodes.Ldc_I4_1);
                            ril.Emit(OpCodes.Call, setResRef);
                            ril.Emit(OpCodes.Ret);
                        }
                        else
                        {
                            var lastRet = rm.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                            var firstNew = ril.Create(OpCodes.Call, getMainRef);
                            ril.InsertBefore(lastRet, firstNew);
                            ril.InsertBefore(lastRet, ril.Create(OpCodes.Callvirt, getSysWRef));
                            ril.InsertBefore(lastRet, ril.Create(OpCodes.Call, getMainRef));
                            ril.InsertBefore(lastRet, ril.Create(OpCodes.Callvirt, getSysHRef));
                            ril.InsertBefore(lastRet, ril.Create(OpCodes.Ldc_I4_1));
                            ril.InsertBefore(lastRet, ril.Create(OpCodes.Call, setResRef));
                            foreach (var ins in rm.Body.Instructions)
                            {
                                if (ins.Operand == lastRet)
                                    ins.Operand = firstNew;
                            }
                        }
                        Console.WriteLine($"[NineSolsPatcher] Patched ResolutionSetting.{mname}() -> Display.main.systemWidth/Height");
                    }

                    // Show true active render resolution (e.g. "960 x 540") in Options -> Graphics
                    string mscorPath = Path.Combine(managedDir, "mscorlib.dll");
                    var dispStrGetter = resType.Methods.FirstOrDefault(m => m.Name == "get_displayStr" && m.HasBody);
                    var scrGetW = scrType?.Methods.FirstOrDefault(m => m.Name == "get_width" && m.Parameters.Count == 0);
                    var scrGetH = scrType?.Methods.FirstOrDefault(m => m.Name == "get_height" && m.Parameters.Count == 0);
                    if (dispStrGetter != null && scrGetW != null && scrGetH != null && File.Exists(mscorPath) &&
                        !dispStrGetter.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "get_width"))
                    {
                        using var mscorAsm = ReadAssembly(mscorPath, managedDir);
                        var sysStrType = mscorAsm.MainModule.GetType("System.String");
                        var concatObj3 = sysStrType?.Methods.FirstOrDefault(m =>
                            m.Name == "Concat" && m.IsStatic && m.Parameters.Count == 3 &&
                            m.Parameters.All(p => p.ParameterType.FullName == "System.Object"));
                        if (concatObj3 != null)
                        {
                            dispStrGetter.Body.Variables.Clear();
                            dispStrGetter.Body.ExceptionHandlers.Clear();
                            var dil = dispStrGetter.Body.GetILProcessor();
                            dil.Clear();
                            dil.Emit(OpCodes.Call, asm.MainModule.ImportReference(scrGetW));
                            dil.Emit(OpCodes.Box, asm.MainModule.TypeSystem.Int32);
                            dil.Emit(OpCodes.Ldstr, " x ");
                            dil.Emit(OpCodes.Call, asm.MainModule.ImportReference(scrGetH));
                            dil.Emit(OpCodes.Box, asm.MainModule.TypeSystem.Int32);
                            dil.Emit(OpCodes.Call, asm.MainModule.ImportReference(concatObj3));
                            dil.Emit(OpCodes.Ret);
                            Console.WriteLine("[NineSolsPatcher] Patched ResolutionSetting.displayStr -> Screen.width x Screen.height");
                        }
                    }
                }
            }
        }

        // Switch AmplifyColorBase to its built-in Mobile LUT quality path (Quality.Mobile = 0)
        // with ApplyDithering = false at the top of OnRenderImage(), cutting full-screen 3D LUT
        // fragment cost on Mali-G52 while preserving scene color grading.
        var acbType = asm.MainModule.GetType("AmplifyColorBase");
        var acOnRender = acbType?.Methods.FirstOrDefault(m => m.Name == "OnRenderImage" && m.HasBody);
        var qField = acbType?.Fields.FirstOrDefault(f => f.Name == "QualityLevel");
        var dithField = acbType?.Fields.FirstOrDefault(f => f.Name == "ApplyDithering");
        if (acOnRender != null && qField != null && dithField != null)
        {
            bool already = acOnRender.Body.Instructions.Take(8).Any(i =>
                i.OpCode == OpCodes.Stfld && i.Operand is FieldReference fr && fr.Name == "QualityLevel");
            if (!already)
            {
                var ail = acOnRender.Body.GetILProcessor();
                var first = acOnRender.Body.Instructions[0];
                ail.InsertBefore(first, ail.Create(OpCodes.Ldarg_0));
                ail.InsertBefore(first, ail.Create(OpCodes.Ldc_I4_0)); // AmplifyColor.Quality.Mobile
                ail.InsertBefore(first, ail.Create(OpCodes.Stfld, qField));
                ail.InsertBefore(first, ail.Create(OpCodes.Ldarg_0));
                ail.InsertBefore(first, ail.Create(OpCodes.Ldc_I4_0)); // ApplyDithering = false
                ail.InsertBefore(first, ail.Create(OpCodes.Stfld, dithField));
                Console.WriteLine("[NineSolsPatcher] Patched AmplifyColorBase.OnRenderImage() -> Quality.Mobile, ApplyDithering=false");
            }
        }

        // Render soft diffuse ambient LightMask (CameraCore.maskTexture & StartMenuLogic.maskTexture)
        // at half screen resolution (width/2 x height/2, e.g. 480x270) with Bilinear filtering,
        // cutting LightMask pixel fill & LPDDR4X traffic by 75% in gameplay (and 93.75% vs 1920x1080
        // on the Main Menu) with virtually imperceptible change to soft light glow.
        string coreModPath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        var camCoreType = asm.MainModule.GetType("CameraCore");
        var updRt = camCoreType?.Methods.FirstOrDefault(m => m.Name == "UpdateRendertexture" && m.HasBody);
        if (camCoreType != null && updRt != null && File.Exists(coreModPath) &&
            !camCoreType.Methods.Any(m => m.Name == "ResizeHalfMask"))
        {
            using var coreAsm = ReadAssembly(coreModPath, managedDir);
            var scrType = coreAsm.MainModule.GetType("UnityEngine.Screen");
            var texType = coreAsm.MainModule.GetType("UnityEngine.Texture");
            var rtType = coreAsm.MainModule.GetType("UnityEngine.RenderTexture");
            var getW = scrType?.Methods.FirstOrDefault(m => m.Name == "get_width");
            var getH = scrType?.Methods.FirstOrDefault(m => m.Name == "get_height");
            var texGetW = texType?.Methods.FirstOrDefault(m => m.Name == "get_width");
            var texGetH = texType?.Methods.FirstOrDefault(m => m.Name == "get_height");
            var texSetW = texType?.Methods.FirstOrDefault(m => m.Name == "set_width");
            var texSetH = texType?.Methods.FirstOrDefault(m => m.Name == "set_height");
            var texSetFilter = texType?.Methods.FirstOrDefault(m => m.Name == "set_filterMode");
            var rtRelease = rtType?.Methods.FirstOrDefault(m => m.Name == "Release" && m.Parameters.Count == 0);
            var rtCreate = rtType?.Methods.FirstOrDefault(m => m.Name == "Create" && m.Parameters.Count == 0);

            var fWidth = camCoreType.Fields.FirstOrDefault(f => f.Name == "width");
            var fHeight = camCoreType.Fields.FirstOrDefault(f => f.Name == "height");
            var fMask = camCoreType.Fields.FirstOrDefault(f => f.Name == "maskTexture");

            if (getW != null && getH != null && texGetW != null && texGetH != null &&
                texSetW != null && texSetH != null && texSetFilter != null &&
                rtRelease != null && rtCreate != null && fWidth != null && fHeight != null && fMask != null)
            {
                var getWRef = asm.MainModule.ImportReference(getW);
                var getHRef = asm.MainModule.ImportReference(getH);
                var texGetWRef = asm.MainModule.ImportReference(texGetW);
                var texGetHRef = asm.MainModule.ImportReference(texGetH);
                var texSetWRef = asm.MainModule.ImportReference(texSetW);
                var texSetHRef = asm.MainModule.ImportReference(texSetH);
                var texSetFilterRef = asm.MainModule.ImportReference(texSetFilter);
                var rtReleaseRef = asm.MainModule.ImportReference(rtRelease);
                var rtCreateRef = asm.MainModule.ImportReference(rtCreate);
                var rtTypeRef = asm.MainModule.ImportReference(rtType);

                // internal static void ResizeHalfMask(RenderTexture rt)
                var helper = new MethodDefinition(
                    "ResizeHalfMask",
                    MethodAttributes.Public | MethodAttributes.Static | MethodAttributes.HideBySig,
                    asm.MainModule.TypeSystem.Void);
                helper.Parameters.Add(new ParameterDefinition("rt", ParameterAttributes.None, rtTypeRef));
                helper.Body.InitLocals = true;
                helper.Body.Variables.Add(new VariableDefinition(asm.MainModule.TypeSystem.Int32)); // mw
                helper.Body.Variables.Add(new VariableDefinition(asm.MainModule.TypeSystem.Int32)); // mh
                var hil = helper.Body.GetILProcessor();
                var lDoResize = hil.Create(OpCodes.Ldarg_0);
                var lRet = hil.Create(OpCodes.Ret);

                // if (rt == null) return;
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Brfalse, lRet));
                // mw = Math.Max(1, Screen.width >> 1); mh = Math.Max(1, Screen.height >> 1);
                hil.Append(hil.Create(OpCodes.Call, getWRef));
                hil.Append(hil.Create(OpCodes.Ldc_I4_1));
                hil.Append(hil.Create(OpCodes.Shr));
                hil.Append(hil.Create(OpCodes.Stloc_0));
                hil.Append(hil.Create(OpCodes.Call, getHRef));
                hil.Append(hil.Create(OpCodes.Ldc_I4_1));
                hil.Append(hil.Create(OpCodes.Shr));
                hil.Append(hil.Create(OpCodes.Stloc_1));
                // if (rt.width == mw && rt.height == mh) return;
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Callvirt, texGetWRef));
                hil.Append(hil.Create(OpCodes.Ldloc_0));
                hil.Append(hil.Create(OpCodes.Bne_Un, lDoResize));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Callvirt, texGetHRef));
                hil.Append(hil.Create(OpCodes.Ldloc_1));
                hil.Append(hil.Create(OpCodes.Beq, lRet));
                // rt.Release(); rt.width = mw; rt.height = mh; rt.filterMode = Bilinear (1); rt.Create();
                hil.Append(lDoResize);
                hil.Append(hil.Create(OpCodes.Callvirt, rtReleaseRef));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldloc_0));
                hil.Append(hil.Create(OpCodes.Callvirt, texSetWRef));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldloc_1));
                hil.Append(hil.Create(OpCodes.Callvirt, texSetHRef));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Ldc_I4_1)); // FilterMode.Bilinear
                hil.Append(hil.Create(OpCodes.Callvirt, texSetFilterRef));
                hil.Append(hil.Create(OpCodes.Ldarg_0));
                hil.Append(hil.Create(OpCodes.Callvirt, rtCreateRef));
                hil.Append(hil.Create(OpCodes.Pop));
                hil.Append(lRet);
                camCoreType.Methods.Add(helper);

                // Rewrite CameraCore.UpdateRendertexture(): update this.width/height, then ResizeHalfMask(this.maskTexture)
                updRt.Body.Variables.Clear();
                updRt.Body.ExceptionHandlers.Clear();
                var uil = updRt.Body.GetILProcessor();
                uil.Clear();
                uil.Emit(OpCodes.Ldarg_0);
                uil.Emit(OpCodes.Call, getWRef);
                uil.Emit(OpCodes.Stfld, fWidth);
                uil.Emit(OpCodes.Ldarg_0);
                uil.Emit(OpCodes.Call, getHRef);
                uil.Emit(OpCodes.Stfld, fHeight);
                uil.Emit(OpCodes.Ldarg_0);
                uil.Emit(OpCodes.Ldfld, fMask);
                uil.Emit(OpCodes.Call, helper);
                uil.Emit(OpCodes.Ret);
                Console.WriteLine("[NineSolsPatcher] Patched CameraCore.UpdateRendertexture() -> half-res Bilinear LightMask");

                // Also resize StartMenuLogic.maskTexture (which otherwise stays 1920x1080 on the Main Menu!)
                var smlType = asm.MainModule.GetType("StartMenuLogic");
                var smlAwake = smlType?.Methods.FirstOrDefault(m => m.Name == "Awake" && m.HasBody);
                var smlMask = smlType?.Fields.FirstOrDefault(f => f.Name == "maskTexture");
                if (smlAwake != null && smlMask != null)
                {
                    var sil = smlAwake.Body.GetILProcessor();
                    var rets = smlAwake.Body.Instructions.Where(i => i.OpCode == OpCodes.Ret).ToList();
                    foreach (var r in rets)
                    {
                        var ld = sil.Create(OpCodes.Ldarg_0);
                        sil.InsertBefore(r, ld);
                        sil.InsertBefore(r, sil.Create(OpCodes.Ldfld, smlMask));
                        sil.InsertBefore(r, sil.Create(OpCodes.Call, helper));
                        foreach (var ins in smlAwake.Body.Instructions)
                        {
                            if (ins.Operand == r)
                                ins.Operand = ld;
                        }
                    }
                    Console.WriteLine("[NineSolsPatcher] Patched StartMenuLogic.Awake() -> half-res Bilinear LightMask");
                }
            }
        }

        PatchMeatDispenserPhysics(asm, managedDir);

        SaveAssembly(asm, dllPath);
    }

    /// <summary>
    /// Fix BouncingSprite &amp; RandomEmitPoolObj pool-reuse physics corruption (e.g. level8 QCmachine
    /// meat dispenser):
    /// 1) Replace default(Quaternion) (0,0,0,0) in RandomEmitPoolObj.EmitObj() with Quaternion.identity.
    /// 2) Snapshot BouncingSprite's initial rest localPositions at the end of Init(), and restore all
    ///    child point localPositions/localRotations and Mesh rest vertices in OnDisable() when returned
    ///    to PoolManager (plus zero/sync Rigidbody2D poses in EnterLevelReset()), so Joint2D.OnEnable()
    ///    on every subsequent pool borrow auto-configures from the exact rest geometry instead of baking
    ///    deformed/rotated positions from the previous break.
    /// </summary>
    private static void PatchMeatDispenserPhysics(AssemblyDefinition asm, string managedDir)
    {
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        string physPath = Path.Combine(managedDir, "UnityEngine.Physics2DModule.dll");
        if (!File.Exists(corePath) || !File.Exists(physPath))
            return;

        using var coreAsm = ReadAssembly(corePath, managedDir);
        using var physAsm = ReadAssembly(physPath, managedDir);

        var quatType = coreAsm.MainModule.GetType("UnityEngine.Quaternion");
        var qIdentityDef = quatType?.Methods.FirstOrDefault(m => m.Name == "get_identity" && m.Parameters.Count == 0);

        // 1. RandomEmitPoolObj.EmitObj(): default(Quaternion) -> Quaternion.identity
        var emitType = asm.MainModule.GetType("RandomEmitPoolObj");
        var emitMethod = emitType?.Methods.FirstOrDefault(m => m.Name == "EmitObj" && m.HasBody);
        if (emitMethod != null && qIdentityDef != null)
        {
            var qIdentityRef = asm.MainModule.ImportReference(qIdentityDef);
            var instrs = emitMethod.Body.Instructions;
            for (int i = 1; i < instrs.Count - 1; i++)
            {
                if (instrs[i].OpCode == OpCodes.Initobj &&
                    instrs[i].Operand is TypeReference tr &&
                    tr.FullName == "UnityEngine.Quaternion" &&
                    (instrs[i - 1].OpCode == OpCodes.Ldloca || instrs[i - 1].OpCode == OpCodes.Ldloca_S) &&
                    (instrs[i + 1].OpCode == OpCodes.Ldloc || instrs[i + 1].OpCode == OpCodes.Ldloc_S ||
                     instrs[i + 1].OpCode == OpCodes.Ldloc_0 || instrs[i + 1].OpCode == OpCodes.Ldloc_1 ||
                     instrs[i + 1].OpCode == OpCodes.Ldloc_2 || instrs[i + 1].OpCode == OpCodes.Ldloc_3))
                {
                    instrs[i - 1].OpCode = OpCodes.Nop;
                    instrs[i - 1].Operand = null;
                    instrs[i].OpCode = OpCodes.Nop;
                    instrs[i].Operand = null;
                    instrs[i + 1].OpCode = OpCodes.Call;
                    instrs[i + 1].Operand = qIdentityRef;
                    Console.WriteLine("[NineSolsPatcher] Patched RandomEmitPoolObj.EmitObj() -> Quaternion.identity");
                    break;
                }
            }
        }

        // 2. Collider2DHitGroundOnceDetector.OnBorrowFromPoolOnEnable(): sync Rigidbody2D rotation/angularVelocity
        var objType = coreAsm.MainModule.GetType("UnityEngine.Object");
        var rbType = physAsm.MainModule.GetType("UnityEngine.Rigidbody2D");
        var objImplicitDef = objType?.Methods.FirstOrDefault(m => m.Name == "op_Implicit" && m.Parameters.Count == 1);
        var rbGetBodyTypeDef = rbType?.Methods.FirstOrDefault(m => m.Name == "get_bodyType" && m.Parameters.Count == 0);
        var rbSetAngVelDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_angularVelocity" && m.Parameters.Count == 1);
        var rbSetRotDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_rotation" && m.Parameters.Count == 1);
        var hitDetType = asm.MainModule.GetType("_3_Script.AttackSystem.HitCheck.Collider2DHitGroundOnceDetector");
        var hitDetOnBorrow = hitDetType?.Methods.FirstOrDefault(m => m.Name == "OnBorrowFromPoolOnEnable" && m.HasBody);
        var hitDetRb = hitDetType?.Fields.FirstOrDefault(f => f.Name == "rb");
        if (hitDetOnBorrow != null && hitDetRb != null && objImplicitDef != null &&
            rbGetBodyTypeDef != null && rbSetRotDef != null && rbSetAngVelDef != null &&
            !hitDetOnBorrow.Body.Instructions.Any(i => i.Operand is MethodReference mr && mr.Name == "set_angularVelocity"))
        {
            var hdObjImpRef = asm.MainModule.ImportReference(objImplicitDef);
            var hdBodyTypeRef = asm.MainModule.ImportReference(rbGetBodyTypeDef);
            var hdSetRotRef = asm.MainModule.ImportReference(rbSetRotDef);
            var hdSetAngVelRef = asm.MainModule.ImportReference(rbSetAngVelDef);
            var hdRet = hitDetOnBorrow.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
            var hdil = hitDetOnBorrow.Body.GetILProcessor();
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldarg_0));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldfld, hitDetRb));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Call, hdObjImpRef));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Brfalse, hdRet));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldarg_0));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldfld, hitDetRb));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Callvirt, hdBodyTypeRef));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldc_I4_2));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Beq, hdRet));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldarg_0));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldfld, hitDetRb));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldc_R4, 0f));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Callvirt, hdSetRotRef));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldarg_0));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldfld, hitDetRb));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Ldc_R4, 0f));
            hdil.InsertBefore(hdRet, hdil.Create(OpCodes.Callvirt, hdSetAngVelRef));
            Console.WriteLine("[NineSolsPatcher] Patched Collider2DHitGroundOnceDetector.OnBorrowFromPoolOnEnable() Rigidbody2D sync");
        }

        // 3. BouncingSprite: rest-pose snapshot and full pool reset on OnDisable / EnterLevelReset
        var bsType = asm.MainModule.GetType("BouncingSprite");
        if (bsType == null || bsType.Fields.Any(f => f.Name == "_restLocalPos"))
            return;

        var bsInit = bsType.Methods.FirstOrDefault(m => m.Name == "Init" && m.HasBody);
        var bsUpdate = bsType.Methods.FirstOrDefault(m => m.Name == "Update" && m.HasBody);
        var bsEnterReset = bsType.Methods.FirstOrDefault(m => m.Name == "EnterLevelReset" && m.HasBody);

        var fMesh = bsType.Fields.FirstOrDefault(f => f.Name == "mesh");
        var fVertices = bsType.Fields.FirstOrDefault(f => f.Name == "vertices");
        var fSpriteAdjustScale = bsType.Fields.FirstOrDefault(f => f.Name == "spriteAdjustScale");
        var fPosPoints = bsType.Fields.FirstOrDefault(f => f.Name == "posPoints");
        var fCentorBody = bsType.Fields.FirstOrDefault(f => f.Name == "centorBody");

        if (bsInit == null || bsUpdate == null || bsEnterReset == null ||
            fMesh == null || fVertices == null || fSpriteAdjustScale == null ||
            fPosPoints == null || fCentorBody == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: BouncingSprite members missing");
            return;
        }

        MethodReference FindCall(MethodDefinition m, Func<MethodReference, bool> pred) =>
            m.Body.Instructions.Select(i => i.Operand as MethodReference).FirstOrDefault(mr => mr != null && pred(mr));

        var listGetCountRef = FindCall(bsInit, mr => mr.Name == "get_Count");
        var listGetItemRef = FindCall(bsInit, mr => mr.Name == "get_Item");
        var goGetRbRef = FindCall(bsInit, mr => mr is GenericInstanceMethod gim &&
            gim.DeclaringType.Name == "GameObject" &&
            gim.Name == "GetComponent" && gim.GenericArguments.Count == 1 && gim.GenericArguments[0].Name == "Rigidbody2D");
        var goGetTransformRef = FindCall(bsInit, mr => mr.Name == "get_transform" && mr.DeclaringType.Name == "GameObject");
        var compGetTransformRef = FindCall(bsInit, mr => mr.Name == "get_transform" && mr.DeclaringType.Name == "Component");
        var compGetGoRef = FindCall(bsEnterReset, mr => mr.Name == "get_gameObject" && mr.DeclaringType.Name == "Component");
        var goGetActiveSelfRef = FindCall(bsEnterReset, mr => mr.Name == "get_activeSelf");
        var trSetLocalRotRef = FindCall(bsEnterReset, mr => mr.Name == "set_localRotation");
        var qIdRef = FindCall(bsEnterReset, mr => mr.Name == "get_identity");
        var trGetLocalPosRef = FindCall(bsUpdate, mr => mr.Name == "get_localPosition");
        var v3MulFloatRef = FindCall(bsUpdate, mr => mr.Name == "op_Multiply");
        var meshSetVerticesRef = FindCall(bsUpdate, mr => mr.Name == "set_vertices");

        var v2Type = coreAsm.MainModule.GetType("UnityEngine.Vector2");
        var v3Type = coreAsm.MainModule.GetType("UnityEngine.Vector3");
        var goType = coreAsm.MainModule.GetType("UnityEngine.GameObject");
        var trCoreType = coreAsm.MainModule.GetType("UnityEngine.Transform");
        var phys2dType = physAsm.MainModule.GetType("UnityEngine.Physics2D");

        var trSetLocalPosDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "set_localPosition" && m.Parameters.Count == 1);
        var trGetLocalRotDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "get_localRotation" && m.Parameters.Count == 0);
        var trGetPosDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "get_position" && m.Parameters.Count == 0);
        var trGetEulerDef = trCoreType?.Methods.FirstOrDefault(m => m.Name == "get_eulerAngles" && m.Parameters.Count == 0);
        var v2ZeroDef = v2Type?.Methods.FirstOrDefault(m => m.Name == "get_zero" && m.Parameters.Count == 0);
        var v2FromV3Def = v2Type?.Methods.FirstOrDefault(m =>
            m.Name == "op_Implicit" && m.Parameters.Count == 1 && m.Parameters[0].ParameterType.FullName == "UnityEngine.Vector3");
        var v3ZDef = v3Type?.Fields.FirstOrDefault(f => f.Name == "z");
        var rbSetVelDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_velocity" && m.Parameters.Count == 1);
        var rbSetPosDef = rbType?.Methods.FirstOrDefault(m => m.Name == "set_position" && m.Parameters.Count == 1);
        var phys2dSyncDef = phys2dType?.Methods.FirstOrDefault(m => m.Name == "SyncTransforms" && m.Parameters.Count == 0);

        if (listGetCountRef == null || listGetItemRef == null || goGetRbRef == null ||
            goGetTransformRef == null || compGetTransformRef == null || compGetGoRef == null ||
            goGetActiveSelfRef == null || trSetLocalRotRef == null || qIdRef == null ||
            trGetLocalPosRef == null || v3MulFloatRef == null || meshSetVerticesRef == null ||
            objImplicitDef == null || trSetLocalPosDef == null || trGetLocalRotDef == null ||
            trGetPosDef == null || trGetEulerDef == null || v2ZeroDef == null || v2FromV3Def == null ||
            v3ZDef == null || rbGetBodyTypeDef == null || rbSetVelDef == null || rbSetAngVelDef == null ||
            rbSetPosDef == null || rbSetRotDef == null || phys2dSyncDef == null)
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: BouncingSprite dependency lookup failed");
            return;
        }

        var v3TypeRef = asm.MainModule.ImportReference(v3Type);
        var quatTypeRef = asm.MainModule.ImportReference(quatType);
        var v3ArrayTypeRef = new ArrayType(v3TypeRef);
        var quatArrayTypeRef = new ArrayType(quatTypeRef);
        var fRestRootLocalRot = new FieldDefinition("_restRootLocalRot", FieldAttributes.Private, quatTypeRef);
        var fRestLocalPos = new FieldDefinition("_restLocalPos", FieldAttributes.Private, v3ArrayTypeRef);
        var fRestLocalRot = new FieldDefinition("_restLocalRot", FieldAttributes.Private, quatArrayTypeRef);
        bsType.Fields.Add(fRestRootLocalRot);
        bsType.Fields.Add(fRestLocalPos);
        bsType.Fields.Add(fRestLocalRot);

        var objImplicitRef = asm.MainModule.ImportReference(objImplicitDef);
        var trSetLocalPosRef = asm.MainModule.ImportReference(trSetLocalPosDef);
        var trGetLocalRotRef = asm.MainModule.ImportReference(trGetLocalRotDef);
        var trGetPosRef = asm.MainModule.ImportReference(trGetPosDef);
        var trGetEulerRef = asm.MainModule.ImportReference(trGetEulerDef);
        var v2ZeroRef = asm.MainModule.ImportReference(v2ZeroDef);
        var v2FromV3Ref = asm.MainModule.ImportReference(v2FromV3Def);
        var v3ZRef = asm.MainModule.ImportReference(v3ZDef);
        var rbGetBodyTypeRef = asm.MainModule.ImportReference(rbGetBodyTypeDef);
        var rbSetVelRef = asm.MainModule.ImportReference(rbSetVelDef);
        var rbSetAngVelRef = asm.MainModule.ImportReference(rbSetAngVelDef);
        var rbSetPosRef = asm.MainModule.ImportReference(rbSetPosDef);
        var rbSetRotRef = asm.MainModule.ImportReference(rbSetRotDef);
        var phys2dSyncRef = asm.MainModule.ImportReference(phys2dSyncDef);

        // Helper 1: private void CaptureRestPose()
        var captureMethod = new MethodDefinition(
            "CaptureRestPose",
            MethodAttributes.Private | MethodAttributes.HideBySig,
            asm.MainModule.TypeSystem.Void);
        captureMethod.Body.InitLocals = true;
        captureMethod.Body.Variables.Add(new VariableDefinition(asm.MainModule.TypeSystem.Int32)); // 0: count
        captureMethod.Body.Variables.Add(new VariableDefinition(asm.MainModule.TypeSystem.Int32)); // 1: i
        var cil = captureMethod.Body.GetILProcessor();
        var cLoop = cil.Create(OpCodes.Ldarg_0);
        var cCond = cil.Create(OpCodes.Ldloc_1);

        cil.Append(cil.Create(OpCodes.Call, phys2dSyncRef));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Call, compGetTransformRef));
        cil.Append(cil.Create(OpCodes.Callvirt, trGetLocalRotRef));
        cil.Append(cil.Create(OpCodes.Stfld, fRestRootLocalRot));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldfld, fPosPoints));
        cil.Append(cil.Create(OpCodes.Callvirt, listGetCountRef));
        cil.Append(cil.Create(OpCodes.Stloc_0));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldloc_0));
        cil.Append(cil.Create(OpCodes.Newarr, v3TypeRef));
        cil.Append(cil.Create(OpCodes.Stfld, fRestLocalPos));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldloc_0));
        cil.Append(cil.Create(OpCodes.Newarr, quatTypeRef));
        cil.Append(cil.Create(OpCodes.Stfld, fRestLocalRot));
        cil.Append(cil.Create(OpCodes.Ldc_I4_0));
        cil.Append(cil.Create(OpCodes.Stloc_1));
        cil.Append(cil.Create(OpCodes.Br, cCond));

        cil.Append(cLoop);
        cil.Append(cil.Create(OpCodes.Ldfld, fRestLocalPos));
        cil.Append(cil.Create(OpCodes.Ldloc_1));
        cil.Append(cil.Create(OpCodes.Ldelema, v3TypeRef));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldfld, fPosPoints));
        cil.Append(cil.Create(OpCodes.Ldloc_1));
        cil.Append(cil.Create(OpCodes.Callvirt, listGetItemRef));
        cil.Append(cil.Create(OpCodes.Callvirt, goGetTransformRef));
        cil.Append(cil.Create(OpCodes.Callvirt, trGetLocalPosRef));
        cil.Append(cil.Create(OpCodes.Stobj, v3TypeRef));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldfld, fRestLocalRot));
        cil.Append(cil.Create(OpCodes.Ldloc_1));
        cil.Append(cil.Create(OpCodes.Ldelema, quatTypeRef));
        cil.Append(cil.Create(OpCodes.Ldarg_0));
        cil.Append(cil.Create(OpCodes.Ldfld, fPosPoints));
        cil.Append(cil.Create(OpCodes.Ldloc_1));
        cil.Append(cil.Create(OpCodes.Callvirt, listGetItemRef));
        cil.Append(cil.Create(OpCodes.Callvirt, goGetTransformRef));
        cil.Append(cil.Create(OpCodes.Callvirt, trGetLocalRotRef));
        cil.Append(cil.Create(OpCodes.Stobj, quatTypeRef));
        cil.Append(cil.Create(OpCodes.Ldloc_1));
        cil.Append(cil.Create(OpCodes.Ldc_I4_1));
        cil.Append(cil.Create(OpCodes.Add));
        cil.Append(cil.Create(OpCodes.Stloc_1));

        cil.Append(cCond);
        cil.Append(cil.Create(OpCodes.Ldloc_0));
        cil.Append(cil.Create(OpCodes.Blt, cLoop));
        cil.Append(cil.Create(OpCodes.Ret));
        bsType.Methods.Add(captureMethod);

        // Call CaptureRestPose() at the end of BouncingSprite.Init()'s try block
        var tryHandler = bsInit.Body.ExceptionHandlers.FirstOrDefault(h => h.HandlerType == ExceptionHandlerType.Catch);
        var leaveIns = tryHandler?.TryEnd?.Previous;
        if (leaveIns != null && (leaveIns.OpCode == OpCodes.Leave || leaveIns.OpCode == OpCodes.Leave_S))
        {
            var iil = bsInit.Body.GetILProcessor();
            var callCapLd = iil.Create(OpCodes.Ldarg_0);
            iil.InsertBefore(leaveIns, callCapLd);
            iil.InsertBefore(leaveIns, iil.Create(OpCodes.Call, captureMethod));
            foreach (var ins in bsInit.Body.Instructions)
            {
                if (ins != callCapLd && ins.Operand == leaveIns)
                    ins.Operand = callCapLd;
            }
        }

        // Helper 2: private void ResetToRestPose(bool syncBodies)
        var resetMethod = new MethodDefinition(
            "ResetToRestPose",
            MethodAttributes.Private | MethodAttributes.HideBySig,
            asm.MainModule.TypeSystem.Void);
        resetMethod.Parameters.Add(new ParameterDefinition("syncBodies", ParameterAttributes.None, asm.MainModule.TypeSystem.Boolean));
        resetMethod.Body.InitLocals = true;
        var vIdx = new VariableDefinition(asm.MainModule.TypeSystem.Int32);           // 0
        var vCnt = new VariableDefinition(asm.MainModule.TypeSystem.Int32);           // 1
        var vGo = new VariableDefinition(asm.MainModule.ImportReference(goType));     // 2
        var vTr = new VariableDefinition(asm.MainModule.ImportReference(trCoreType)); // 3
        var vVec = new VariableDefinition(v3TypeRef);                                 // 4
        var vRb = new VariableDefinition(asm.MainModule.ImportReference(rbType));     // 5
        foreach (var v in new[] { vIdx, vCnt, vGo, vTr, vVec, vRb })
            resetMethod.Body.Variables.Add(v);

        var mil = resetMethod.Body.GetILProcessor();
        var lAfterRootRot = mil.Create(OpCodes.Ldarg_1);
        var lCheckCenterRb = mil.Create(OpCodes.Ldarg_0);
        var lResetPoints = mil.Create(OpCodes.Ldarg_0);
        var lPtCond = mil.Create(OpCodes.Ldloc, vIdx);
        var lPtBody = mil.Create(OpCodes.Ldarg_0);
        var lPtRb = mil.Create(OpCodes.Ldarg_1);
        var lPtNext = mil.Create(OpCodes.Ldloc, vIdx);
        var lCheckSync = mil.Create(OpCodes.Ldarg_1);
        var lDone = mil.Create(OpCodes.Ret);

        // if (_restLocalPos == null) return;
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fRestLocalPos));
        mil.Append(mil.Create(OpCodes.Brtrue, lAfterRootRot));
        mil.Append(mil.Create(OpCodes.Ret));

        // if (!syncBodies) transform.localRotation = _restRootLocalRot;
        mil.Append(lAfterRootRot);
        mil.Append(mil.Create(OpCodes.Brtrue, lCheckCenterRb));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Call, compGetTransformRef));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fRestRootLocalRot));
        mil.Append(mil.Create(OpCodes.Callvirt, trSetLocalRotRef));

        // if (syncBodies && centorBody != null) zero velocity & sync position/rotation
        mil.Append(lCheckCenterRb);
        mil.Append(mil.Create(OpCodes.Ldfld, fCentorBody));
        mil.Append(mil.Create(OpCodes.Stloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldarg_1));
        mil.Append(mil.Create(OpCodes.Brfalse, lResetPoints));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Call, objImplicitRef));
        mil.Append(mil.Create(OpCodes.Brfalse, lResetPoints));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Call, v2ZeroRef));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetVelRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldc_R4, 0f));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetAngVelRef));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Call, compGetTransformRef));
        mil.Append(mil.Create(OpCodes.Stloc, vTr));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Callvirt, trGetPosRef));
        mil.Append(mil.Create(OpCodes.Call, v2FromV3Ref));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetPosRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Callvirt, trGetEulerRef));
        mil.Append(mil.Create(OpCodes.Stloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldfld, v3ZRef));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetRotRef));

        // Reset posPoints[i] localPosition/localRotation, vertices[i], and (when active) point Rigidbody2Ds
        mil.Append(lResetPoints);
        mil.Append(mil.Create(OpCodes.Ldfld, fRestLocalPos));
        mil.Append(mil.Create(OpCodes.Ldlen));
        mil.Append(mil.Create(OpCodes.Conv_I4));
        mil.Append(mil.Create(OpCodes.Stloc, vCnt));
        mil.Append(mil.Create(OpCodes.Ldc_I4_0));
        mil.Append(mil.Create(OpCodes.Stloc, vIdx));
        mil.Append(mil.Create(OpCodes.Br, lPtCond));

        mil.Append(lPtBody);
        mil.Append(mil.Create(OpCodes.Ldfld, fPosPoints));
        mil.Append(mil.Create(OpCodes.Ldloc, vIdx));
        mil.Append(mil.Create(OpCodes.Callvirt, listGetItemRef));
        mil.Append(mil.Create(OpCodes.Stloc, vGo));
        mil.Append(mil.Create(OpCodes.Ldloc, vGo));
        mil.Append(mil.Create(OpCodes.Call, objImplicitRef));
        mil.Append(mil.Create(OpCodes.Brfalse, lPtNext));

        mil.Append(mil.Create(OpCodes.Ldloc, vGo));
        mil.Append(mil.Create(OpCodes.Callvirt, goGetTransformRef));
        mil.Append(mil.Create(OpCodes.Stloc, vTr));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fRestLocalPos));
        mil.Append(mil.Create(OpCodes.Ldloc, vIdx));
        mil.Append(mil.Create(OpCodes.Ldelema, v3TypeRef));
        mil.Append(mil.Create(OpCodes.Ldobj, v3TypeRef));
        mil.Append(mil.Create(OpCodes.Stloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Ldloc, vVec));
        mil.Append(mil.Create(OpCodes.Callvirt, trSetLocalPosRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fRestLocalRot));
        mil.Append(mil.Create(OpCodes.Ldloc, vIdx));
        mil.Append(mil.Create(OpCodes.Ldelema, quatTypeRef));
        mil.Append(mil.Create(OpCodes.Ldobj, quatTypeRef));
        mil.Append(mil.Create(OpCodes.Callvirt, trSetLocalRotRef));

        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fVertices));
        mil.Append(mil.Create(OpCodes.Brfalse, lPtRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vIdx));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fVertices));
        mil.Append(mil.Create(OpCodes.Ldlen));
        mil.Append(mil.Create(OpCodes.Conv_I4));
        mil.Append(mil.Create(OpCodes.Bge, lPtRb));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fVertices));
        mil.Append(mil.Create(OpCodes.Ldloc, vIdx));
        mil.Append(mil.Create(OpCodes.Ldelema, v3TypeRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fSpriteAdjustScale));
        mil.Append(mil.Create(OpCodes.Call, v3MulFloatRef));
        mil.Append(mil.Create(OpCodes.Stobj, v3TypeRef));

        mil.Append(lPtRb);
        mil.Append(mil.Create(OpCodes.Brfalse, lPtNext));
        mil.Append(mil.Create(OpCodes.Ldloc, vGo));
        mil.Append(mil.Create(OpCodes.Callvirt, goGetRbRef));
        mil.Append(mil.Create(OpCodes.Stloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Call, objImplicitRef));
        mil.Append(mil.Create(OpCodes.Brfalse, lPtNext));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Call, v2ZeroRef));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetVelRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldc_R4, 0f));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetAngVelRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Callvirt, trGetPosRef));
        mil.Append(mil.Create(OpCodes.Call, v2FromV3Ref));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetPosRef));
        mil.Append(mil.Create(OpCodes.Ldloc, vTr));
        mil.Append(mil.Create(OpCodes.Callvirt, trGetEulerRef));
        mil.Append(mil.Create(OpCodes.Stloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldloc, vRb));
        mil.Append(mil.Create(OpCodes.Ldloc, vVec));
        mil.Append(mil.Create(OpCodes.Ldfld, v3ZRef));
        mil.Append(mil.Create(OpCodes.Callvirt, rbSetRotRef));

        mil.Append(lPtNext);
        mil.Append(mil.Create(OpCodes.Ldc_I4_1));
        mil.Append(mil.Create(OpCodes.Add));
        mil.Append(mil.Create(OpCodes.Stloc, vIdx));

        mil.Append(lPtCond);
        mil.Append(mil.Create(OpCodes.Ldloc, vCnt));
        mil.Append(mil.Create(OpCodes.Blt, lPtBody));

        // Restore mesh.vertices & call Physics2D.SyncTransforms() when active
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fMesh));
        mil.Append(mil.Create(OpCodes.Call, objImplicitRef));
        mil.Append(mil.Create(OpCodes.Brfalse, lCheckSync));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fVertices));
        mil.Append(mil.Create(OpCodes.Brfalse, lCheckSync));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fMesh));
        mil.Append(mil.Create(OpCodes.Ldarg_0));
        mil.Append(mil.Create(OpCodes.Ldfld, fVertices));
        mil.Append(mil.Create(OpCodes.Callvirt, meshSetVerticesRef));

        mil.Append(lCheckSync);
        mil.Append(mil.Create(OpCodes.Brfalse, lDone));
        mil.Append(mil.Create(OpCodes.Call, phys2dSyncRef));
        mil.Append(lDone);
        bsType.Methods.Add(resetMethod);

        // Add OnDisable(): restore rest localPositions/localRotations/vertices before next pool borrow
        var onDisable = new MethodDefinition(
            "OnDisable",
            MethodAttributes.Public | MethodAttributes.HideBySig,
            asm.MainModule.TypeSystem.Void);
        var dil = onDisable.Body.GetILProcessor();
        dil.Emit(OpCodes.Ldarg_0);
        dil.Emit(OpCodes.Ldc_I4_0);
        dil.Emit(OpCodes.Call, resetMethod);
        dil.Emit(OpCodes.Ret);
        bsType.Methods.Add(onDisable);

        // Rewrite EnterLevelReset(): if (gameObject.activeSelf) ResetToRestPose(true);
        bsEnterReset.Body.Variables.Clear();
        bsEnterReset.Body.ExceptionHandlers.Clear();
        var ril = bsEnterReset.Body.GetILProcessor();
        ril.Clear();
        var lErRet = ril.Create(OpCodes.Ret);
        ril.Append(ril.Create(OpCodes.Ldarg_0));
        ril.Append(ril.Create(OpCodes.Call, compGetGoRef));
        ril.Append(ril.Create(OpCodes.Callvirt, goGetActiveSelfRef));
        ril.Append(ril.Create(OpCodes.Brfalse, lErRet));
        ril.Append(ril.Create(OpCodes.Ldarg_0));
        ril.Append(ril.Create(OpCodes.Ldc_I4_1));
        ril.Append(ril.Create(OpCodes.Call, resetMethod));
        ril.Append(lErRet);

        Console.WriteLine("[NineSolsPatcher] Patched BouncingSprite rest-pose snapshot and pool reset in Assembly-CSharp.dll");
    }

    /// <summary>
    /// Optimize Unity Post-Processing v2 for Mali-G52:
    /// 1) Force BloomRenderer to use Unity's mobile-optimized fastMode (4-tap Prefilter4/
    ///    Downsample4/UpsampleBox + BLOOM_LOW) instead of 13-tap desktop tent bloom.
    /// 2) Switch RuntimeUtilities.defaultHDRRenderTextureFormat from DefaultHDR (9, 64-bit
    ///    GL_RGBA16F) to RGB111110Float (22, 32-bit GL_R11F_G11F_B10F), halving LPDDR4X
    ///    bandwidth on HDR post-processing and Bloom render targets without visual loss.
    /// 3) Force m_Camera.allowMSAA = false in PostProcessLayer.InitLegacy() so HDR cameras
    ///    never allocate multisampled FBO resolves on tiled Mali GPUs.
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
        bool modified = false;

        // 1. BloomRenderer.Render: force fastMode = true
        var rendererType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.BloomRenderer");
        var renderMethod = rendererType?.Methods.FirstOrDefault(m => m.Name == "Render" && m.HasBody);
        if (renderMethod != null)
        {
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
                    instrs[i - 2].OpCode = OpCodes.Ldc_I4_1;
                    instrs[i - 2].Operand = null;
                    instrs[i - 1].OpCode = OpCodes.Nop;
                    instrs[i - 1].Operand = null;
                    instrs[i].OpCode = OpCodes.Nop;
                    instrs[i].Operand = null;
                    instrs[i + 1].OpCode = OpCodes.Nop;
                    instrs[i + 1].Operand = null;
                    replaced++;
                    modified = true;
                }
            }
            if (replaced > 0)
                Console.WriteLine($"[NineSolsPatcher] Enabled mobile fastMode Bloom ({replaced} sites) in Unity.Postprocessing.Runtime.dll");
            else
                Console.WriteLine("[NineSolsPatcher] BloomRenderer.Render fastMode already patched");
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: BloomRenderer.Render not found");
        }

        // 2. RuntimeUtilities.get_defaultHDRRenderTextureFormat(): DefaultHDR (9) -> RGB111110Float (22)
        var utilType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.RuntimeUtilities");
        var hdrFmt = utilType?.Methods.FirstOrDefault(m => m.Name == "get_defaultHDRRenderTextureFormat" && m.HasBody);
        if (hdrFmt != null)
        {
            var first = hdrFmt.Body.Instructions[0];
            if (GetLdcI4Value(first) == 22)
            {
                Console.WriteLine("[NineSolsPatcher] RuntimeUtilities.defaultHDRRenderTextureFormat already RGB111110Float (22)");
            }
            else
            {
                hdrFmt.Body.Variables.Clear();
                hdrFmt.Body.ExceptionHandlers.Clear();
                var il = hdrFmt.Body.GetILProcessor();
                il.Clear();
                il.Emit(OpCodes.Ldc_I4_S, (sbyte)22); // RenderTextureFormat.RGB111110Float
                il.Emit(OpCodes.Ret);
                modified = true;
                Console.WriteLine("[NineSolsPatcher] Patched RuntimeUtilities.defaultHDRRenderTextureFormat() -> RGB111110Float (22)");
            }
        }
        else
        {
            Console.Error.WriteLine("[NineSolsPatcher] Warning: RuntimeUtilities.get_defaultHDRRenderTextureFormat not found");
        }

        // 3. PostProcessLayer.InitLegacy(): force m_Camera.allowMSAA = false
        string corePath = Path.Combine(managedDir, "UnityEngine.CoreModule.dll");
        var pplType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.PostProcessLayer");
        var initLegacy = pplType?.Methods.FirstOrDefault(m => m.Name == "InitLegacy" && m.HasBody);
        var camField = pplType?.Fields.FirstOrDefault(f => f.Name == "m_Camera");
        if (initLegacy != null && camField != null && File.Exists(corePath))
        {
            bool alreadyPatched = initLegacy.Body.Instructions.Any(i =>
                i.Operand is MethodReference mr && mr.Name == "set_allowMSAA");
            if (alreadyPatched)
            {
                Console.WriteLine("[NineSolsPatcher] PostProcessLayer.InitLegacy() already disables allowMSAA");
            }
            else
            {
                using var coreAsm = ReadAssembly(corePath, managedDir);
                var camType = coreAsm.MainModule.GetType("UnityEngine.Camera");
                var setMsaaDef = camType?.Methods.FirstOrDefault(m => m.Name == "set_allowMSAA" && m.Parameters.Count == 1);
                if (setMsaaDef != null)
                {
                    var setMsaaRef = asm.MainModule.ImportReference(setMsaaDef);
                    var il = initLegacy.Body.GetILProcessor();
                    var retIns = initLegacy.Body.Instructions.Last(i => i.OpCode == OpCodes.Ret);
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldarg_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldfld, camField));
                    il.InsertBefore(retIns, il.Create(OpCodes.Ldc_I4_0));
                    il.InsertBefore(retIns, il.Create(OpCodes.Callvirt, setMsaaRef));
                    modified = true;
                    Console.WriteLine("[NineSolsPatcher] Patched PostProcessLayer.InitLegacy() -> m_Camera.allowMSAA = false");
                }
                else
                {
                    Console.Error.WriteLine("[NineSolsPatcher] Warning: Camera.set_allowMSAA not found");
                }
            }
        }

        // 4. Dithering.Render(): keep m_NoiseTextureIndex pinned to 0 instead of cycling 64 textures every frame
        var dithType = asm.MainModule.GetType("UnityEngine.Rendering.PostProcessing.Dithering");
        var dithRender = dithType?.Methods.FirstOrDefault(m => m.Name == "Render" && m.HasBody);
        if (dithRender != null)
        {
            int pinned = 0;
            foreach (var ins in dithRender.Body.Instructions)
            {
                if (ins.OpCode == OpCodes.Ldc_I4_1)
                {
                    ins.OpCode = OpCodes.Ldc_I4_0; // m_NoiseTextureIndex + 0 -> stays at blueNoise64[0]
                    pinned++;
                    modified = true;
                }
            }
            if (pinned > 0)
                Console.WriteLine("[NineSolsPatcher] Pinned PostProcessing Dithering blue-noise index to 0 (no 64-texture rotation)");
        }

        if (modified)
            SaveAssembly(asm, dllPath);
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
