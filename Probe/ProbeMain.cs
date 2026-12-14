using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using HarmonyLib;
using MelonLoader;
using Il2Cpp;
using Il2CppFormulaBase;
using Il2CppGameLogic;
using Il2CppAssets.Scripts.GameCore.Managers;
using Decimal = Il2CppSystem.Decimal;

[assembly: MelonInfo(typeof(ManiaInMuseProbe.ProbeMain), "ManiaInMuseProbe", "1.0.0", "SanwuQian", "")]
[assembly: MelonGame("PeroPeroGames", "MuseDash")]

namespace ManiaInMuseProbe;

// 探针：测量「跳跃能躲避齿轮的时间」和「齿轮本身的判定时间」。
// 只读不改游戏逻辑，把所有关键事件按歌曲时间写到 [ManiaInMuse] probe.log。
internal static class ProbeLog
{
    private static readonly string LogPath = System.IO.Path.Combine("UserData", "ManiaInMuse", "probe.log");

    internal static void Reset()
    {
        try
        {
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(LogPath));
            if (System.IO.File.Exists(LogPath))
                System.IO.File.Delete(LogPath);
        }
        catch { }
    }

    internal static void Write(string msg)
    {
        MelonLogger.Msg("[probe] " + msg);
        try
        {
            System.IO.File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {msg}\n");
        }
        catch { }
    }
}

public class ProbeMain : MelonMod
{
    public override void OnInitializeMelon()
    {
        ProbeLog.Reset();
        ProbeLog.Write("probe ready");
    }

    internal static float St()
    {
        try
        {
            var sb = StageBattleComponent.instance;
            return sb != null ? sb.timeFromMusicStart : -1f;
        }
        catch
        {
            return -1f;
        }
    }

    internal static string T(float v) => v < 0f ? "?" : v.ToString("0.000");

    internal static string D(Decimal d)
    {
        try { return Decimal.ToSingle(d).ToString("0.###"); }
        catch { return "?"; }
    }

    internal static string NoteInfo(MusicData md)
    {
        if (md == null) return "md=null";
        try
        {
            float tick = -1f;
            try { tick = Decimal.ToSingle(md.tick); } catch { }
            var nd = md.noteData;
            string type = nd != null ? ((int)nd.type).ToString() : "?";
            string id = nd != null ? (nd.id ?? "?") : "?";
            string pathway = nd != null ? nd.pathway.ToString() : "?";
            return $"tick={tick:0.000} type={type} id={id} pathway={pathway} isAir={md.isAir}";
        }
        catch (Exception ex)
        {
            return "noteinfo-error:" + ex.Message;
        }
    }

    // ---------- 歌曲开始：导出齿轮 / 收集音符的配置 ----------
    [HarmonyPatch(typeof(StageBattleComponent), nameof(StageBattleComponent.GameStart))]
    private static class GameStartHook
    {
        private static void Postfix()
        {
            ProbeLog.Write($"GAME_START t={T(St())}");
            try
            {
                var sb = StageBattleComponent.instance;
                if (sb == null) return;
                var arr = sb.GetMusicData();
                if (arr == null) return;

                var seen = new HashSet<string>();
                foreach (var md in arr)
                {
                    if (md == null || md.noteData == null) continue;
                    var nd = md.noteData;
                    int type = (int)nd.type;
                    if (type != 2 && type != 7) continue;

                    string key = type + "|" + (nd.id ?? "");
                    if (!seen.Add(key)) continue;

                    ProbeLog.Write($"CFG type={type} id={nd.id} pathway={nd.pathway} damage={nd.damage} speed={nd.speed} jumpNote={nd.jumpNote} " +
                        $"Lperf={D(nd.left_perfect_range)} Lgreat={D(nd.left_great_range)} Rperf={D(nd.right_perfect_range)} Rgreat={D(nd.right_great_range)} " +
                        $"leftRange={D(nd.leftRange)} rightRange={D(nd.rightRange)}");
                }

                // 全部齿轮时刻（G=地面齿轮, A=空中齿轮），便于和 JUMP/HURT 时间对照
                var gears = new List<string>();
                foreach (var md in arr)
                {
                    if (md == null || md.noteData == null) continue;
                    if ((int)md.noteData.type != 2) continue;
                    float tick = -1f;
                    try { tick = Decimal.ToSingle(md.tick); } catch { }
                    gears.Add($"{tick:0.000}{(md.isAir ? "A" : "G")}");
                }
                ProbeLog.Write("GEARS " + string.Join(" ", gears));
            }
            catch (Exception ex)
            {
                ProbeLog.Write("cfg dump failed: " + ex.Message);
            }
        }
    }

    // ---------- 起跳 / 落地（角色动作层） ----------
    [HarmonyPatch(typeof(AbstractGirlManager), nameof(AbstractGirlManager.SetJumpingAction))]
    private static class JumpActionHook
    {
        private static void Prefix(object[] __args)
        {
            bool value = __args.Length > 0 && __args[0] is bool b && b;
            ProbeLog.Write($"JUMP_ACTION {(value ? "ON" : "OFF")} t={T(St())}");
        }
    }

    // ---------- 空中键按下（起跳瞬间） ----------
    [HarmonyPatch(typeof(GirlActionController), nameof(GirlActionController.JumpAttack))]
    private static class JumpAttackHook
    {
        private static void Prefix()
        {
            ProbeLog.Write($"JUMP_ATTACK t={T(St())}");
        }
    }

    // ---------- 角色受伤 ----------
    [HarmonyPatch]
    private static class HurtHook
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            var types = new[]
            {
                typeof(AbstractGirlManager),
                typeof(GeneralGirlManager),
                typeof(RinLenDoubleManager),
                typeof(TaoistGirlManager)
            };

            foreach (var t in types)
            {
                var m = AccessTools.Method(t, "Hurt", Type.EmptyTypes);
                if (m != null) yield return m;
            }
        }

        private static void Prefix(MethodBase __originalMethod)
        {
            string owner = __originalMethod != null && __originalMethod.DeclaringType != null
                ? __originalMethod.DeclaringType.Name
                : "?";
            ProbeLog.Write($"HURT by {owner}.Hurt t={T(St())}");
        }
    }

    // ---------- 漏掉音符（含被齿轮命中时的回调） ----------
    [HarmonyPatch(typeof(AbstractGirlManager), "BeMissed", new[] { typeof(MusicData) })]
    private static class MissHook
    {
        private static void Prefix(object[] __args)
        {
            var md = __args.Length > 0 ? __args[0] as MusicData : null;
            ProbeLog.Write($"MISS {NoteInfo(md)} t={T(St())}");
        }
    }

    // ---------- 敌人/齿轮的 MissAndHurt ----------
    [HarmonyPatch(typeof(BaseEnemyObjectController), nameof(BaseEnemyObjectController.MissAndHurt))]
    private static class EnemyMissHurtHook
    {
        private static void Prefix(object[] __args)
        {
            var md = __args.Length > 0 ? __args[0] as MusicData : null;
            bool arg1 = __args.Length > 1 && __args[1] is bool b && b;
            ProbeLog.Write($"ENEMY_MISS_HURT {NoteInfo(md)} arg1={arg1} t={T(St())}");
        }
    }
}
