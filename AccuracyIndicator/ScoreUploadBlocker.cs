using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using Il2CppAccount;
using Il2CppAssets.Scripts.GameCore.Managers;

namespace AccuracyIndicator;

// 方案 A：拦截结算时的分数上传，防止使用 Mod 时把成绩上传到服务器。
// 除拦截外，还在上传链路的几个关键节点打日志（[upload] 前缀），用于确认真正的上传入口：
//   1. StatisticsManager.UploadScore        —— 拦截
//   2. GameAccountSystem.UploadScore        —— 拦截
//   3. GameAccountSystem.PrepareUploadScore —— 仅记录（上传载荷准备）
//   4. AccountSystem / AccountManager.SendToGameBackend —— 仅记录（账号后端发包）
// 如果拦住之后仍出现 3/4 的日志，说明还有别的上传通道。
internal static class ScoreUploadBlocker
{
    private const string Tag = "[ManiaInMuse] [upload]";

    // ---------- 1. 统计管理器：UploadScore(SceneUploadResultData) ----------
    [HarmonyPatch(typeof(StatisticsManager), "UploadScore")]
    internal static class BlockStatisticsUploadScore
    {
        private static void Prepare() => MelonLogger.Msg($"{Tag} patch active: StatisticsManager.UploadScore");

        private static bool Prefix(object[] __args)
        {
            MelonLogger.Msg($"[ManiaInMuse] Blocked score upload: StatisticsManager.UploadScore ({Summarize(__args)})");
            return false;
        }
    }

    // ---------- 2. 账号系统：UploadScore(SceneUploadResultData, List<Beat>, Action<int>) ----------
    [HarmonyPatch(typeof(GameAccountSystem), "UploadScore")]
    internal static class BlockGameAccountUploadScore
    {
        private static void Prepare() => MelonLogger.Msg($"{Tag} patch active: GameAccountSystem.UploadScore");

        private static bool Prefix(object[] __args)
        {
            MelonLogger.Msg($"[ManiaInMuse] Blocked score upload: GameAccountSystem.UploadScore ({Summarize(__args)})");
            return false;
        }
    }

    // ---------- 3. 仅记录：上传载荷准备 ----------
    [HarmonyPatch(typeof(GameAccountSystem), "PrepareUploadScore")]
    internal static class TracePrepareUploadScore
    {
        private static void Prepare() => MelonLogger.Msg($"{Tag} patch active: GameAccountSystem.PrepareUploadScore");

        private static void Postfix(object[] __args, object __result)
        {
            MelonLogger.Msg($"{Tag} trace PrepareUploadScore called ({Summarize(__args)}), payload={CountOf(__result)} keys");
        }
    }

    // ---------- 4. 仅记录：账号后端发包（最低层，真正走 HTTP 前） ----------
    [HarmonyPatch]
    internal static class TraceBackendSend
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            string[] typeNames =
            {
                "Il2CppPeroTools2.Account.AccountSystem",
                "Il2CppPeroTools2.Account.Internal.AccountManager"
            };

            const BindingFlags Flags = BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.Static;

            foreach (string typeName in typeNames)
            {
                var type = AccessTools.TypeByName(typeName);
                if (type == null)
                {
                    MelonLogger.Warning($"{Tag} type not found: {typeName}");
                    continue;
                }

                bool found = false;
                foreach (var method in type.GetMethods(Flags))
                {
                    if (method.Name != "SendToGameBackend")
                        continue;

                    found = true;
                    yield return method;
                }

                if (!found)
                    MelonLogger.Warning($"{Tag} SendToGameBackend not found on {typeName}");
            }
        }

        private static void Prefix(object[] __args)
        {
            string url = ArgText(__args, 0);
            string proto = ArgText(__args, 1);
            MelonLogger.Msg($"{Tag} trace SendToGameBackend url={url} proto={proto}");
        }
    }

    // ---------- 辅助 ----------

    private static string ArgText(object[] args, int index)
    {
        if (args == null || index >= args.Length)
            return "?";

        var value = args[index];
        if (value == null)
            return "null";

        try
        {
            return value.ToString() ?? value.GetType().Name;
        }
        catch
        {
            return value.GetType().Name;
        }
    }

    private static string Summarize(object[] args)
    {
        if (args == null || args.Length == 0)
            return "no args";

        var first = args[0];
        if (first == null)
            return "arg0=null";

        try
        {
            var scoreProperty = first.GetType().GetProperty("score");
            if (scoreProperty != null)
                return "score=" + scoreProperty.GetValue(first);
        }
        catch
        {
            // 读取失败时退回类型名
        }

        return "arg0=" + first.GetType().Name;
    }

    private static int CountOf(object result)
    {
        if (result == null)
            return -1;

        try
        {
            var countProperty = result.GetType().GetProperty("Count");
            if (countProperty != null && countProperty.GetValue(result) is int count)
                return count;
        }
        catch
        {
            // 忽略
        }

        return -1;
    }
}
