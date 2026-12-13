using System;
using System.Text.RegularExpressions;

namespace TiefseeFilterApp
{
    // 读元数据用到的常量和正则（从 Program.cs 挪出来：安卓版也要用，见 android\KokomiViewer\KokomiViewer.csproj）
    internal static partial class Program
    {
        private static readonly Regex Date8Re = new Regex(@"^(?:19|20)\d{2}(?:0[1-9]|1[0-2])(?:0[1-9]|[12]\d|3[01])$", RegexOptions.Compiled);
        private static readonly Regex CtrlCharsRe = new Regex(@"[\x00-\x08\x0b\x0c\x0e-\x1f]+", RegexOptions.Compiled);
        // 元数据文本可能很长且不规整：这几条正则都带匹配超时（审查 S10），调用处捕获 RegexMatchTimeoutException
        private static readonly Regex A1111ModelRe = new Regex(@"(?:^|[,\r\n])[ \t]*Model[ \t]*:[ \t]*([^,\r\n]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500));
        private static readonly Regex JsonModelNameRe = new Regex(@"""model_name""\s*:\s*""([^""]+)""", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500));
        // NAI 的 Source：「NovelAI Diffusion V5 0ADF9AB7」；哈希后面常紧跟 EXIF 乱码（审查 S2），只取版本号与 8 位哈希
        private static readonly Regex NaiSourceBlobRe = new Regex(@"(NovelAI\s+Diffusion(?:\s+V\d+(?:\.\d+)?)?(?:\s+[0-9A-Fa-f]{8})?)", RegexOptions.Compiled | RegexOptions.IgnoreCase, TimeSpan.FromMilliseconds(500));
    }
}
