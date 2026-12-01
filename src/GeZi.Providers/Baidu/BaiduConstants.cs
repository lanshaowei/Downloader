// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  lanshaowei
//
// 本文件为衍生分支新增（百度网盘支持），以 AGPL-3.0-or-later 发布。
// 上游项目（原作者 Yi Yuan）与原始版权声明见：
// https://github.com/huaotem-bot/GeZi-downloader
//
// This program is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as published by
// the Free Software Foundation, either version 3 of the License, or
// (at your option) any later version.
//
// This program is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0>.

using System;
using System.Text;
using GeZi.Core.Api;

namespace GeZi.Providers.Baidu
{
    /// <summary>
    /// 百度网盘（pan.baidu.com）的端点、固定参数与错误码字典。
    /// <para>
    /// <b>与夸克/UC/阿里/迅雷最大的不同：鉴权是 Cookie（BDUSS），而且「取链」与「下载」必须用两套 UA。</b>
    /// 取链走网页 API（share/list、sharedownload…），这些接口按**浏览器会话**判定，
    /// UA 必须是桌面浏览器；下载直链则必须把 UA 换成 <c>pan.baidu.com</c>，
    /// 否则 &gt;50MB 的文件会被 CDN 直接 403（见 <see cref="Core.Support.PanClientProfile"/>）。
    /// </para>
    /// <para>
    /// 另一个坑是**分享短码**：链接形态是 <c>https://pan.baidu.com/s/1{22位码}</c>，
    /// 其中开头那个 <c>1</c> 是固定的装饰位。
    /// <list type="bullet">
    /// <item><description><c>share/verify</c> / <c>share/list</c> 的短码用<b>去掉 1 之后</b>的 22 位码；</description></item>
    /// <item><description><c>share/tplconfig</c>、<c>api/sharedownload</c> 的 <c>surl</c> 用<b>带 1</b> 的 23 位码。</description></item>
    /// </list>
    /// 两者不一致是百度的历史包袱，写反了就是「链接不存在」，所以这里集中成两个方法，别到处手拼。
    /// </para>
    /// </summary>
    public static class BaiduConstants
    {
        /// <summary>业务 API 主机（分享与网盘管理接口都在这一个域名下）。</summary>
        public const string ApiBase = "https://pan.baidu.com";

        /// <summary>
        /// 固定的应用标识。百度的 Web API 会校验它，缺了会被判成非法请求。
        /// </summary>
        public const string AppId = "250528";

        /// <summary>固定渠道标识（网页端 chunlei）。</summary>
        public const string Channel = "chunlei";

        /// <summary>客户端类型（0 = 网页）。</summary>
        public const string ClientType = "0";

        public const string Referer = "https://pan.baidu.com/";
        public const string Origin = "https://pan.baidu.com";

        /// <summary>
        /// 取链用的 UA（网页版浏览器身份）。
        /// <para>真正的取值放在 <see cref="Core.Support.PanClientProfile"/>（取链层与下载层共用一份档案），
        /// 这里只做转发，避免两处各写一份、改了一处忘了另一处。</para>
        /// </summary>
        public const string ApiUa = GeZi.Core.Support.PanClientProfile.BaiduApiUa;

        /// <summary>
        /// 下载直链用的 UA。
        /// <para>必须是 <c>pan.baidu.com</c>，不能用浏览器 UA ——
        /// refs/LinkSwift 原文：「此服务直接访问超过 50MB 文件的直链会导致服务器回报 403，
        /// 如需访问，请修改用户代理(UA)为 "pan.baidu.com"」。</para>
        /// </summary>
        public const string DlUa = GeZi.Core.Support.PanClientProfile.BaiduDownloadUa;

        // ---------------- 端点 ----------------

        /// <summary>
        /// 提取码校验：<c>POST /share/verify?surl={22位码}</c>。
        /// <para>返回 <c>{errno, randsk}</c>；<c>randsk</c> 是这次分享的会话密钥，
        /// base64 之后就是列目录 / 取链要带的 <c>sekey</c>。</para>
        /// <para>
        /// 🚨 2026-12-01 真机校正：老协议里的 <c>/share/init</c> **已经被百度风控硬拦**
        /// （浏览器同源 fetch 直接 "Failed to fetch"，连状态码都拿不到），
        /// 现在的分享页调的是 <c>/share/list</c>，见 <see cref="ShareListPath"/>。
        /// </para>
        /// </summary>
        public const string ShareVerifyPath = "/share/verify";

        /// <summary>
        /// 分享目录列表：<c>GET /share/list</c>。
        /// <para>百度没有「目录 fid」的概念，目录是用<b>路径</b>（如 <c>/数学/线性代数</c>）定位的。</para>
        /// <para>
        /// 🚨 2026-12-01 真机校正：这个接口有<b>两种互斥的调用形态</b>，
        /// 参数少一个就拿不到想要的东西：
        /// <list type="number">
        /// <item><description><b>分享根目录</b>：<c>shorturl={22位码}</c> + <c>root=1</c>。
        ///       响应里带 <c>share_id</c> / <c>uk</c> / <c>title</c> / 根目录条目。</description></item>
        /// <item><description><b>分享内子目录</b>：<c>uk</c> + <c>shareid</c> + <c>dir={绝对路径}</c>，
        ///       <b>绝对不能带 root</b>（带了 root=1 就会退回根目录那份列表）。
        ///       <c>dir</c> 传 <c>/</c> 会直接报 errno 2。</description></item>
        /// </list>
        /// 两种形态的响应结构一致：<c>{errno, share_id, uk, title, cur_total, list}</c>。
        /// </para>
        /// </summary>
        public const string ShareListPath = "/share/list";

        /// <summary>
        /// 取链签名：<c>GET /share/tplconfig</c>，返回 <c>{errno, data:{sign, timestamp}}</c>。
        /// <para><c>sign</c> 是给 <c>/api/sharedownload</c> 用的临时签名，必须**先取再取链**，且两者要挨着发。</para>
        /// </summary>
        public const string TplConfigPath = "/share/tplconfig";

        /// <summary>
        /// 免转存直链：<c>POST /api/sharedownload</c>。
        /// <para>一次只能查一个 <c>fs_id</c>（百度这个接口不支持把多个 fs_id 混在一个数组里批量查），
        /// 批量文件只能逐个查。</para>
        /// </summary>
        public const string SharedownloadPath = "/api/sharedownload";

        /// <summary>
        /// 转存到自己的网盘：<c>POST /share/transfer</c>。
        /// <para>这是「免转存取链失败」时的兜底路径 —— 转存完用 PCS 接口换直链。</para>
        /// </summary>
        public const string ShareTransferPath = "/share/transfer";

        /// <summary>
        /// 文件管理（删除）：<c>POST /api/filemanager?opera=delete</c>。
        /// <para>body 是 <c>filelist=[{"path":"..."}]</c>，按<b>路径</b>删，不是按 id。</para>
        /// </summary>
        public const string FileManagerPath = "/api/filemanager";

        /// <summary>
        /// PCS 文件接口：<c>/rest/2.0/xpan/file</c>（列目录 / 按 id 删除）。
        /// </summary>
        public const string XpanFilePath = "/rest/2.0/xpan/file";

        /// <summary>
        /// PCS 多媒体接口：<c>/rest/2.0/xpan/multimedia</c>（<c>method=filemetas&amp;dlink=1</c> 换直链）。
        /// </summary>
        public const string XpanMultimediaPath = "/rest/2.0/xpan/multimedia";

        /// <summary>容量查询：<c>GET /api/quota</c>。</summary>
        public const string QuotaPath = "/api/quota";

        /// <summary>
        /// 模板变量：<c>GET /api/gettemplatevariable</c>，用来取 <c>bdstoken</c> 与 <c>username</c>。
        /// <para>
        /// 🚨 2026-11-30 真机校正：路径是 <c>/api/gettemplatevariable</c>，
        /// <b>不是</b> <c>/api/templatevariable</c>。后者现在直接 <b>404</b>（实测），
        /// 一旦取不到 bdstoken，所有取链 / 转存 / 删除路径都会在第一步就抛错。
        /// </para>
        /// <para>
        /// 响应结构是 <c>{"errno":0,"result":{"username":"…","bdstoken":"…"}}</c> ——
        /// 值在 <c>result</c> 下，不是 <c>data</c> 下。
        /// </para>
        /// </summary>
        public const string TemplateVariablePath = "/api/gettemplatevariable";

        /// <summary>登录页地址（内嵌登录 / 打开浏览器都用它）。</summary>
        public const string LoginUrl = "https://pan.baidu.com/disk/main";

        /// <summary>登录态主键：Cookie 里必须有它才算已登录。</summary>
        public const string CookieKeyBduss = "BDUSS";

        /// <summary>
        /// 从「模板变量」响应里取字段值。
        /// <para>
        /// 🚨 2026-11-30 真机实测：真实响应是
        /// <c>{"errno":0,"result":{"username":"…","bdstoken":"…"}}</c> ——
        /// 值挂在 <c>result</c> 下，**不在** <c>data</c> 下。
        /// 老结构一并兼容，免得服务端哪天再换一次就整条链路报废。
        /// </para>
        /// </summary>
        public static string ReadTemplateValue(object res, string field)
        {
            if (res == null || string.IsNullOrEmpty(field)) return "";

            string v = PanJson.AsString(PanJson.GetPath(res, "result", field));
            if (string.IsNullOrEmpty(v))
                v = PanJson.AsString(PanJson.GetPath(res, "data", field));
            if (string.IsNullOrEmpty(v))
                v = PanJson.AsString(PanJson.Get(res, field));
            return v ?? "";
        }

        /// <summary>
        /// <c>BDCLND</c>：URL 解码后前 4 位就是 <c>bdstoken</c>。
        /// <para>拿得到它就不必再请求接口取 token（少一次往返，也少一次风控）。</para>
        /// </summary>
        public const string CookieKeyBdclnd = "BDCLND";

        // ---------------- 参数 ----------------

        /// <summary>列表接口单页条数（百度上限 100）。</summary>
        public const int PageSize = 100;

        /// <summary>
        /// 单次列目录最多取多少条。
        /// <para>设上限是为了防止服务端 <c>has_more</c> 一直为真时把内存吃光；
        /// 500 条已经足够覆盖绝大多数分享，超出部分由上层提示用户自行进入子目录。</para>
        /// </summary>
        public const int MaxListEntries = 500;

        /// <summary>
        /// 逐个取直链时每个文件之间的间隔（毫秒）。
        /// <para>百度对 <c>/api/sharedownload</c> 的频率很敏感，连发容易被判风控，这里保守地隔 1 秒。</para>
        /// </summary>
        public const int SharedownloadIntervalMs = 1000;

        /// <summary>单次 HTTP 请求超时（秒）。</summary>
        public const int TimeoutSeconds = 30;

        /// <summary>
        /// 转存副本的存放目录（自己网盘里的绝对路径）。
        /// <para>固定成 <c>/apps/GeZi/{短码}</c>：同一个分享的转存副本永远落在同一个目录，
        /// 这样「取完链之后清理」只要按目录前缀找就行，不会到处留垃圾目录。</para>
        /// </summary>
        public const string TransferDirRoot = "/apps/GeZi";

        // ---------------- 错误码 ----------------

        /// <summary>成功。</summary>
        public const int ErrOk = 0;

        /// <summary>提取码错误。</summary>
        public const int ErrPasscodeWrong = -9;

        /// <summary>分享不存在 / 已被取消 / 文件已删除。</summary>
        public const int ErrShareInvalid = -4;

        /// <summary>页面不存在或已过期。</summary>
        public const int ErrPageExpired = 112;

        /// <summary>需要重新授权（登录态失效，Cookie 过期）。</summary>
        public const int ErrNeedReauthorize = 9019;

        /// <summary>
        /// 未授权。
        /// <para>百度 PCS 接口（<c>/rest/2.0/xpan/*</c>）设计上是给 OAuth <c>access_token</c> 用的，
        /// 纯 Cookie 方式取链时经常直接回这个码。</para>
        /// </summary>
        public const int ErrUnauthorized = -6;

        /// <summary>
        /// 分享已被取消。
        /// <para>2026-12-01 真机实测：<c>/share/list</c> 对已取消的分享回
        /// <c>errno=-21, show_msg="来晚啦，该分享已被取消"</c>。</para>
        /// </summary>
        public const int ErrShareCancelled = -21;

        /// <summary>
        /// 参数错误 / 链接格式不对。
        /// <para>2026-12-01 真机实测：<c>errno=2, show_msg="啊哦，链接出错了"</c>。
        /// 调 <c>/share/list</c> 时最常见的原因是<b>漏了 root=1</b> 或 <b>多带了 root=1</b>。</para>
        /// </summary>
        public const int ErrBadParam = 2;

        /// <summary>需要提取码。</summary>
        public const int ErrNeedPasscode = -12;

        /// <summary>链接不存在（短码不对）。</summary>
        public const int ErrLinkNotFound = 105;

        /// <summary>
        /// 把百度的 errno 翻译成一句人话。
        /// <para>只覆盖「能确定含义」的码，其余一律带 errno 原样报出 ——
        /// 宁可给一个带编号的原始错误，也不要编一个可能错误的解释。</para>
        /// </summary>
        public static string DescribeErrno(int errno)
        {
            switch (errno)
            {
                case ErrOk:
                    return "成功";
                case ErrPasscodeWrong:
                    return "提取码错误";
                case ErrShareInvalid:
                    return "链接已失效（分享不存在、已被取消或文件已被删除）";
                case ErrPageExpired:
                    return "链接已失效或页面已过期";
                case ErrNeedReauthorize:
                    return "登录态已失效，需要重新授权（请重新复制一次 Cookie）";
                case ErrUnauthorized:
                    // 🚨 2026-11-30 真机实测：/api/quota 带着**只有 BDUSS** 的 Cookie 时，
                    // 百度回的是 HTTP 400 + {"errmsg":"用户未登录","errno":-6}。
                    // 也就是说 -6 在网页 API 上表示「这串 Cookie 不被识别」，
                    // 常见原因不是过期，而是**不完整**（缺 BAIDUID / BDCLND / STOKEN）。
                    return "未登录：Cookie 不完整或已失效（只带 BDUSS 不够，百度会话还绑着 BAIDUID / BDCLND）";
                case ErrShareCancelled:
                    return "分享已被取消";
                case ErrBadParam:
                    return "链接格式不对或参数缺失（百度回的是「啊哦，链接出错了」）";
                case ErrNeedPasscode:
                    return "该分享需要提取码";
                case ErrLinkNotFound:
                    return "链接不存在（短码不对）";
                default:
                    return "服务端返回错误 errno=" + errno;
            }
        }

        // ---------------- 短码 / sekey ----------------

        /// <summary>
        /// 把上层给的分享 ID 归一成「去掉开头 1 的 22 位短码」。
        /// <para><see cref="Core.Api.PanShareRef.ShareId"/> 里存的就是这个形态（解析链接时已经剥掉了 1），
        /// 这里再兜一层：万一有人直接塞了 <c>/s/1{22位}</c> 的完整串进来，
        /// 且长度正好是 23，就把它剥成 22 位。</para>
        /// <para>⚠️ 只在长度 &gt; 22 时才剥 —— 22 位码本身**可能**以 1 开头，
        /// 无条件剥会把合法的短码改坏。</para>
        /// </summary>
        public static string NormalizeShortCode(string shareId)
        {
            string s = (shareId ?? "").Trim();
            if (s.Length > 22 && s[0] == '1')
                s = s.Substring(1);
            return s;
        }

        /// <summary>
        /// 拼 <c>share/verify</c>、<c>share/list</c> 用的短码：<b>不带</b>开头的 1（22 位）。
        /// <para>
        /// 🚨 2026-12-01 真机校正：老协议里 <c>/share/init</c> 用的是这个形态，
        /// 现在换成了 <c>/share/verify</c> 与 <c>/share/list</c> 的 <c>shorturl</c>，
        /// 形态没变（22 位、不带 1）。官方前端 JS 里也明确写着
        /// <c>if (e.shorturl) { e.shorturl = e.shorturl.slice(1) }</c>。
        /// </para>
        /// </summary>
        public static string SurlForVerify(string shortCode)
        {
            return NormalizeShortCode(shortCode);
        }

        /// <summary>
        /// 拼 <c>tplconfig</c> / <c>sharedownload</c> 用的 <c>surl</c>：<b>带</b>开头的 1。
        /// </summary>
        public static string SurlForDownload(string shortCode)
        {
            return "1" + NormalizeShortCode(shortCode);
        }

        /// <summary>
        /// 把 <c>randsk</c> 变成接口要的 <c>sekey</c>（<c>randsk</c> 的 UTF-8 字节做 base64）。
        /// <para>⚠️ 不是「随便找个加密方式」—— 百度服务端是拿 base64 解回来跟它自己存的 randsk 比对的，
        /// 少了这一步就是 <c>errno -9</c> / 空列表。</para>
        /// </summary>
        public static string BuildSeKey(string randsk)
        {
            if (string.IsNullOrEmpty(randsk))
                return "";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(randsk));
        }

        /// <summary>
        /// <c>logid</c>：<c>base64(UTF8(BAIDUID))</c>。
        /// <para>百度用它给一次请求链路做标识；取不到 BAIDUID 时用短码顶上（不能为空）。</para>
        /// </summary>
        public static string BuildLogId(string baiduid, string fallbackSeed)
        {
            string seed = string.IsNullOrEmpty(baiduid) ? (fallbackSeed ?? "") : baiduid;
            if (string.IsNullOrEmpty(seed))
                seed = "gezi";
            return Convert.ToBase64String(Encoding.UTF8.GetBytes(seed));
        }
    }
}
