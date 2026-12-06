using System;
using System.IO;

namespace GeZi.Web
{
    public static class WebAssets
    {
        public static string Sanitize(string name)
        {
            foreach (var c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return string.IsNullOrWhiteSpace(name) ? "download.bin" : name;
        }
        public static string UrlFileName(string url)
        {
            try { return Path.GetFileName(new Uri(url).LocalPath) ?? "download.bin"; }
            catch { return "download.bin"; }
        }
    }
}
