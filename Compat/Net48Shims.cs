// GeZi 飞牛版技术验证 —— net48 → net8 兼容层
// 目的：不改 GeZi 原业务代码，提供 net8 下缺失的 Windows/.NET Framework API 替身。
// 本文件为验证用途编写，遵循原项目 AGPL-3.0 许可。

using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace System.Web.Script.Serialization
{
    /// <summary>
    /// JavaScriptSerializer 的 net8 替身。
    /// DeserializeObject 保持返回 Dictionary&lt;string,object&gt; / object[] / 基础类型，
    /// 与 System.Text.Json 的 JsonElement→object 映射一致，GeZi 原代码无需改动。
    /// </summary>
    public sealed class JavaScriptSerializer
    {
        public int MaxJsonLength { get; set; }

        public object DeserializeObject(string json)
        {
            if (string.IsNullOrEmpty(json)) return null;
            using (var doc = JsonDocument.Parse(json, new JsonDocumentOptions
            {
                AllowTrailingCommas = true,
                CommentHandling = JsonCommentHandling.Skip,
                MaxDepth = 256
            }))
            {
                return Convert(doc.RootElement);
            }
        }

        public T Deserialize<T>(string json)
        {
            return JsonSerializer.Deserialize<T>(json);
        }

        public string Serialize(object o)
        {
            return JsonSerializer.Serialize(o);
        }

        private static object Convert(JsonElement e)
        {
            switch (e.ValueKind)
            {
                case JsonValueKind.Object:
                    var d = new Dictionary<string, object>();
                    foreach (var p in e.EnumerateObject()) d[p.Name] = Convert(p.Value);
                    return d;
                case JsonValueKind.Array:
                    var list = new List<object>();
                    foreach (var i in e.EnumerateArray()) list.Add(Convert(i));
                    return list.ToArray();
                case JsonValueKind.String: return e.GetString();
                case JsonValueKind.Number:
                    if (e.TryGetInt64(out var l)) return l;
                    if (e.TryGetDouble(out var dbl)) return dbl;
                    return e.GetRawText();
                case JsonValueKind.True: return true;
                case JsonValueKind.False: return false;
                case JsonValueKind.Null:
                case JsonValueKind.Undefined: return null;
                default: return e.GetRawText();
            }
        }
    }
}

namespace System.Security.Cryptography
{
    public enum DataProtectionScope { CurrentUser, LocalMachine }

    /// <summary>ProtectedData 的 net8 替身（AES-GCM + 派生密钥）。</summary>
    public static class ProtectedData
    {
        public static byte[] Protect(byte[] raw, byte[] entropy, DataProtectionScope scope)
        {
            byte[] key = Derive(entropy, scope);
            byte[] nonce = RandomNumberGenerator.GetBytes(12);
            byte[] tag = new byte[16];
            byte[] cipher = new byte[raw.Length];
            using (var aes = new AesGcm(key, 16))
                aes.Encrypt(nonce, raw, cipher, tag);
            var outBuf = new byte[nonce.Length + tag.Length + cipher.Length];
            Buffer.BlockCopy(nonce, 0, outBuf, 0, nonce.Length);
            Buffer.BlockCopy(tag, 0, outBuf, nonce.Length, tag.Length);
            Buffer.BlockCopy(cipher, 0, outBuf, nonce.Length + tag.Length, cipher.Length);
            return outBuf;
        }

        public static byte[] Unprotect(byte[] enc, byte[] entropy, DataProtectionScope scope)
        {
            byte[] key = Derive(entropy, scope);
            int n = 12, t = 16;
            if (enc.Length < n + t) throw new CryptographicException("cipher too short");
            var nonce = new byte[n]; var tag = new byte[t]; var cipher = new byte[enc.Length - n - t];
            Buffer.BlockCopy(enc, 0, nonce, 0, n);
            Buffer.BlockCopy(enc, n, tag, 0, t);
            Buffer.BlockCopy(enc, n + t, cipher, 0, cipher.Length);
            var plain = new byte[cipher.Length];
            using (var aes = new AesGcm(key, 16))
                aes.Decrypt(nonce, cipher, tag, plain);
            return plain;
        }

        private static byte[] Derive(byte[] entropy, DataProtectionScope scope)
        {
            // 验证期用固定盐保证同机重启后密文可解；正式版应换成 Docker secret。
            byte[] salt = Encoding.UTF8.GetBytes("GeZi-net8-verify-" + scope);
            using (var kdf = new Rfc2898DeriveBytes(entropy ?? new byte[0], salt, 10000, HashAlgorithmName.SHA256))
                return kdf.GetBytes(32);
        }
    }
}

namespace System.Security.Principal
{
    public sealed class WindowsIdentity
    {
        public static WindowsIdentity GetCurrent() => null;
        public object User => null;
    }
}

namespace System.Security.AccessControl
{
    public enum AccessControlType { Allow, Deny }
    public enum FileSystemRights { FullControl }
    public sealed class FileSystemAccessRule
    {
        public FileSystemAccessRule(object identity, FileSystemRights rights, AccessControlType type) { }
    }
    public sealed class FileSecurity
    {
        public void SetAccessRuleProtection(bool isProtected, bool preserveInheritance) { }
        public void AddAccessRule(FileSystemAccessRule rule) { }
    }
}

namespace Microsoft.Win32
{
    /// <summary>Registry 的最小替身：一律返回"未安装"，因为 Linux 上确实没有 WebView2。</summary>
    public static class Registry
    {
        public static object OpenSubKey(string name) => null;
        public static object LocalMachine => null;
        public static object CurrentUser => null;
        public static RegistryHive[] Hives => new RegistryHive[0];
    }
    public enum RegistryHive { LocalMachine, CurrentUser }
}
