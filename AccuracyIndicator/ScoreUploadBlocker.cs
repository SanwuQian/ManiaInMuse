using HarmonyLib;
using MelonLoader;
using Il2CppAccount;
using Il2CppAssets.Scripts.GameCore.Managers;

namespace AccuracyIndicator;

// 方案 A：拦截结算时的成绩上传。
// 只保留两个拦截点 + 一条关键日志，避免刷屏。
internal static class ScoreUploadBlocker
{
    [HarmonyPatch(typeof(StatisticsManager), "UploadScore")]
    internal static class BlockStatisticsUploadScore
    {
        private static bool Prefix(object[] __args)
        {
            MelonLogger.Msg($"[ManiaInMuse] Blocked score upload: StatisticsManager.UploadScore ({Summarize(__args)})");
            return false;
        }
    }

    [HarmonyPatch(typeof(GameAccountSystem), "UploadScore")]
    internal static class BlockGameAccountUploadScore
    {
        private static bool Prefix(object[] __args)
        {
            MelonLogger.Msg($"[ManiaInMuse] Blocked score upload: GameAccountSystem.UploadScore ({Summarize(__args)})");
            return false;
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
}
