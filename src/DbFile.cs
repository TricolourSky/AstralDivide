using System;
using System.IO;
using SPTarkov.Server.Core.Helpers.Server;

namespace AstralDivide;

/// 读模组目录里文件的两个小工具：读 JSON 出错时点名是哪个文件、坏在哪；去掉开头的 UTF-8 BOM。
static class DbFile
{
    /// 读一份 JSON：缺了、读不懂、读出来是空的都抛 InvalidDataException，消息开头是文件名、后面是坏在哪（外面一层记 Error、跳过这一块）
    internal static T Read<T>(ModHelper mod, string root, string relative) where T : class
    {
        if (!File.Exists(Path.Combine(root, relative))) throw new InvalidDataException($"{relative} 不在");
        T? data;
        try { data = mod.GetJsonDataFromFile<T>(root, relative); }
        catch (Exception e) { throw new InvalidDataException($"{relative} 读不懂（{e.Message}）", e); }
        return data ?? throw new InvalidDataException($"{relative} 是空的");
    }

    /// 读文件的字节，开头是 UTF-8 BOM（EF BB BF）就去掉（JsonDocument.Parse 不认 BOM）；没有 BOM 原样返回
    internal static ReadOnlyMemory<byte> WithoutBom(string path)
    {
        var bytes = File.ReadAllBytes(path);
        var bom = bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF;
        return bom ? bytes.AsMemory(3) : bytes;
    }
}
