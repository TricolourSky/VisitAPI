using System;
using System.Security.Cryptography;
using System.Text;

namespace VisitAPI.Compiler;

/// 生成 24 位十六进制 id：按「来源字符串」算 SHA256，同一份源文件每次编译都得到同一串 id。
/// ⚠️ 必须可复现，不能换成 Guid.NewGuid() 之类的随机源：对话进度、任务状态、变量值都按 id 存在玩家档案里，
/// 每次编译换一批 id，玩家重装一次模组进度就静悄悄地全丢了。
public static class Ids
{
    /// parts = 唯一确定这个东西的几段信息，例如 ("dialogue", 剧本名, 商人id)、("line", 剧本名, 节点名, "3")；段之间用 \u0000 分隔，不会和内容撞
    public static string Make(params string[] parts)
    {
        var seed = string.Join('\u0000', parts);
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(seed));
        return Convert.ToHexStringLower(hash.AsSpan(0, 12));   // 12 字节 = 24 个十六进制字符
    }

    /// 「任务 X 由对话完成」用的变量 id。⚠️ 不带文件名：同一个任务可能在两份 .dlg 里都被 complete，
    /// 两边必须写同一个变量（对话、触发点、任务分类都用这一个）。
    public static string FinishVariable(string questId) => Make("var", "finish", questId);

    /// 「任务 X 判失败」用的变量 id（对话 `setstatus X=Fail` 和触发点 `-> fail X` 共用一个，同样不带文件名）。
    /// 编译器写 `fail\*.json`，服务端 QuestFailPatcher 给 X 的 conditions.Fail 追加 GlobalVariableValue(这个变量 >= 1)：变量一写，客户端自己判失败、自己报服务端
    public static string FailVariable(string questId) => Make("var", "fail", questId);
}
