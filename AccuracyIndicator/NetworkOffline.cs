using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using Il2CppPeroTools2.Commons;

namespace AccuracyIndicator;

// 完全离线：直接掐断游戏的所有 HTTP 请求。
// 拦的是 PeroTools2 的网络出口 WebUtils.SendToUrl，登录、存档、商店、公告、排行榜全部走这里。
// 由 Player.cfg 的 ForceOffline 控制（默认 true = 开 Mod 即离线）。
internal static class NetworkOffline
{
    private const string Tag = "[ManiaInMuse] [offline]";

    private static int _blocked;

    internal static bool Enabled => Main.ActiveConfig == null || Main.ActiveConfig.ForceOffline;

    // ---------- 1. 真正的发包入口：SendToUrl(PeroWebRequest) ----------
    [HarmonyPatch(typeof(WebUtils), "SendToUrl", new[] { typeof(WebUtils.PeroWebRequest) })]
    internal static class BlockSendRequest
    {
        private static void Prepare() =>
            MelonLogger.Msg($"{Tag} patch active: WebUtils.SendToUrl(PeroWebRequest), offline={(Enabled ? "ON" : "OFF")}");

        private static bool Prefix(WebUtils.PeroWebRequest __0, ref WebUtils.PeroWebRequest __result)
        {
            if (!Enabled)
                return true;

            string url = "?";
            string method = "?";
            try
            {
                url = __0 != null ? __0.url : "null";
                method = __0 != null ? __0.method : "null";
            }
            catch
            {
                // 忽略读取异常
            }

            _blocked++;
            MelonLogger.Msg($"{Tag} blocked #{_blocked}: {method} {url}");

            __result = __0;
            return false;
        }
    }

    // ---------- 2. 字符串重载：SendToUrl(string, string, ...) ----------
    // 万一它没有走上面那个重载，这里同样拦掉，避免漏网。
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
    }
}
