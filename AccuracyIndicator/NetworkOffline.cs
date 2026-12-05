using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using Il2CppPeroTools2.Commons;

namespace AccuracyIndicator;

// 完全离线：不真正发任何 HTTP 请求，但也不让游戏干等——
// 在 PeroTools2 的网络出口 WebUtils.SendToUrl 处直接跳过分包，
// 并用协程在下一帧回调它的 start / fail / complete，
// 等价于"网络请求立刻失败"，游戏会走它自己的离线/错误分支。
// 由 Player.cfg 的 ForceOffline 控制（默认 true = 开 Mod 即离线）。
internal static class NetworkOffline
{
    private const string Tag = "[ManiaInMuse] [offline]";

    private static int _blocked;
    private static int _callbackErrors;

    internal static bool Enabled => Main.ActiveConfig == null || Main.ActiveConfig.ForceOffline;

    // ---------- 1. 真正的发包入口：SendToUrl(PeroWebRequest) ----------
    [HarmonyPatch(typeof(WebUtils), "SendToUrl", new[] { typeof(WebUtils.PeroWebRequest) })]
    internal static class BlockSendRequest
    {
        private static void Prepare() =>
            MelonLogger.Msg($"{Tag} patch active: WebUtils.SendToUrl(PeroWebRequest), offline={(Enabled ? "ON" : "OFF")}");

        private static bool Prefix(WebUtils.PeroWebRequest __0)
        {
            if (!Enabled)
                return true;

            string url = "?";
            string method = "?";
            Il2CppSystem.Action onStart = null;
            Il2CppSystem.Action<long, string> onFail = null;
            Il2CppSystem.Action onComplete = null;

            try
            {
                if (__0 != null)
                {
                    url = __0.url ?? "?";
                    method = __0.method ?? "?";
                    onStart = __0.startCallback;
                    onFail = __0.faillCallback;
                    onComplete = __0.completeCallback;
                }
            }
            catch
            {
                // 忽略读取异常
            }

            _blocked++;
            MelonLogger.Msg($"{Tag} blocked #{_blocked}: {method} {url}");

            StartFailure(onStart, onFail, onComplete);
            return false;
        }
    }

    // ---------- 2. 字符串重载：SendToUrl(string, string, ...) ----------
    [HarmonyPatch]
    internal static class BlockSendUrlByString
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var type = AccessTools.TypeByName("Il2CppPeroTools2.Commons.WebUtils");
            if (type == null)
            {
                MelonLogger.Warning($"{Tag} type not found: Il2CppPeroTools2.Commons.WebUtils");
                yield break;
            }

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;
            foreach (var method in type.GetMethods(Flags))
            {
                if (method.Name != "SendToUrl")
                    continue;
                if (method.GetParameters().Length <= 1)
                    continue;

                yield return method;
            }
        }

        private static bool Prefix(object[] __args, ref WebUtils.PeroWebRequest __result)
        {
            if (!Enabled)
                return true;

            string url = __args.Length > 0 ? (__args[0]?.ToString() ?? "null") : "?";
            string method = __args.Length > 1 ? (__args[1]?.ToString() ?? "null") : "?";

            _blocked++;
            MelonLogger.Msg($"{Tag} blocked #{_blocked}: {method} {url}");

            Il2CppSystem.Action onStart = Arg<Il2CppSystem.Action>(__args, 5);
            Il2CppSystem.Action<long, string> onFail = Arg<Il2CppSystem.Action<long, string>>(__args, 4);
            Il2CppSystem.Action onComplete = Arg<Il2CppSystem.Action>(__args, 6);

            StartFailure(onStart, onFail, onComplete);

            try
            {
                __result = new WebUtils.PeroWebRequest();
            }
            catch
            {
                __result = null;
            }

            return false;
        }

        private static T Arg<T>(object[] args, int index) where T : class
        {
            if (args == null || index >= args.Length)
                return null;

            return args[index] as T;
        }
    }

    // ---------- 模拟"网络立刻失败" ----------
    private static void StartFailure(Il2CppSystem.Action onStart, Il2CppSystem.Action<long, string> onFail, Il2CppSystem.Action onComplete)
    {
        try
        {
            MelonCoroutines.Start(FailLater(onStart, onFail, onComplete));
        }
        catch (Exception ex)
        {
            ReportCallbackError("coroutine", ex);
        }
    }

    private static IEnumerator FailLater(Il2CppSystem.Action onStart, Il2CppSystem.Action<long, string> onFail, Il2CppSystem.Action onComplete)
    {
        // 等一帧，让调用方先退出当前栈，避免在 Prefix 里同步回调造成重入
        yield return null;

        try
        {
            onStart?.Invoke();
        }
        catch (Exception ex)
        {
            ReportCallbackError("start", ex);
        }

        yield return null;

        try
        {
            onFail?.Invoke(-1L, "offline");
        }
        catch (Exception ex)
        {
            ReportCallbackError("fail", ex);
        }

        try
        {
            onComplete?.Invoke();
        }
        catch (Exception ex)
        {
            ReportCallbackError("complete", ex);
        }
    }

    private static void ReportCallbackError(string stage, Exception ex)
    {
        _callbackErrors++;
        if (_callbackErrors <= 20)
            MelonLogger.Warning($"{Tag} callback error ({stage}): {ex.GetType().Name}: {ex.Message}");
    }
}
