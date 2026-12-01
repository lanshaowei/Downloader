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
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using GeZi.Core.Api;
using GeZi.Core.Models;
using GeZi.Core.Support;

namespace GeZi.Providers.Baidu
{
    /// <summary>
    /// 百度网盘（pan.baidu.com）客户端，实现统一的 <see cref="IPanProvider"/>。
    /// <para>
    /// <b>鉴权：Cookie（BDUSS）。</b>用户从浏览器开发者工具里复制整串 Cookie 即可，
    /// 也允许只粘 BDUSS 的值（没有 <c>=</c>），后者会被包成 <c>BDUSS=xxx</c>。
    /// </para>
    /// <para>
    /// <b>取链两条路，按顺序尝试：</b>
    /// <list type="number">
    /// <item><description><b>免转存</b>（<c>/share/tplconfig</c> → <c>/api/sharedownload</c>）：
    ///       不往用户网盘里写任何东西。非会员账号、或文件超出直链大小限制时这条路会失败。</description></item>
    /// <item><description><b>转存兜底</b>（<c>/share/transfer</c> → <c>/rest/2.0/xpan/multimedia</c>）：
    ///       先把文件转存到 <c>/apps/GeZi/{短码}</c>，再用 PCS 接口换直链。
    ///       转存产生的副本 id 记在 <see cref="DownloadLink.StoredId"/>，
    ///       <b>必须等下载结束后</b>由 <see cref="CleanupStoredAsync"/> 清掉 ——
    ///       直链是 CDN 回源模式，源文件一删，正在下的分片会全部回源失败。</description></item>
    /// </list>
    /// </para>
    /// <para>
    /// <b>⚠️ 双 UA 规矩：</b>取链必须用浏览器 UA（网页 API 按会话判定），
    /// 下载直链必须把 UA 换成 <c>pan.baidu.com</c>，否则 &gt;50MB 的文件会被 CDN 直接 403。
    /// 两边的档案都在 <see cref="PanClientProfile"/>，这里取链用 <c>ApiUserAgent</c>，
    /// 下载侧由上层用 <c>DownloadUserAgent</c>。
    /// </para>
    /// <para>
    /// <b>✅ 已做端到端真机验证（2026-12-01）**：用真实账号跑通了
    /// 「校验登录态 → 列分享根目录 → 进子目录 → 取免转存直链 → 真实下载」整条链路，
    /// 直链以 <c>pan.baidu.com</c> UA 取回 HTTP 206、字节数与文件大小一致。
    /// 协议细节（尤其是 <c>/share/list</c> 的两种互斥形态与 <c>/share/init</c> 已被风控硬拦）
    /// 见 <c>docs/MULTI-PAN.md</c> §3.5，并由
    /// <c>tests/GeZi.SelfTest/BaiduContractTest.cs</c> 的 mock 契约测试钉住。
    /// </para>
    /// </summary>
    public sealed class BaiduClient : IPanProvider
    {
        private readonly HttpClient _http;
        private readonly HttpClientHandler _handler;

        /// <summary>原始 Cookie 串（带 <c>BDUSS=…</c> 形式），直接塞进请求头。</summary>
        private readonly string _cookieStr;

        /// <summary>API 根地址（默认 pan.baidu.com；自检时指向本地 mock 服务器）。</summary>
        private readonly string _apiBase;

        /// <summary>Cookie 解析出来的键值（大小写不敏感），用于取 BAIDUID / BDCLND。</summary>
        private readonly Dictionary<string, string> _cookieValues;

        /// <summary>
        /// 分享会话缓存：短码 → 本次分享的凭证。
        /// <para>键用**短码**（去掉开头 1 的 22 位）而不是 shareid ——
        /// 因为 shareid 是分享根目录列表的**响应**，调它之前根本不知道；
        /// 用短码做键才能在「取凭证前先查缓存」。</para>
        /// </summary>
        private readonly Dictionary<string, ShareSession> _sessions =
            new Dictionary<string, ShareSession>(StringComparer.Ordinal);

        /// <summary>分享目录里 fs_id → 路径（用于把上层传来的 id 还原成目录路径）。</summary>
        private readonly Dictionary<string, string> _sharePathByFsId =
            new Dictionary<string, string>(StringComparer.Ordinal);

        /// <summary>自己网盘的 fs_id → 路径（删除时按路径删；也用于目录导航）。</summary>
        private readonly Dictionary<string, string> _ownPathByFsId =
            new Dictionary<string, string>(StringComparer.Ordinal);

        private readonly object _lock = new object();

        /// <summary>bdstoken 的进程内缓存。</summary>
        private string _bdstoken = "";

        /// <summary>
        /// bdstoken 的互斥闸门。
        /// <para>并发取链时多个人同时去 templatevariable 拿 token 会互相覆盖，
        /// 这里串行化，保证只请求一次。</para>
        /// </summary>
        private readonly SemaphoreSlim _bdstokenGate = new SemaphoreSlim(1, 1);

        private string _lastError = "";
        private bool _disposed;

        /// <summary>
        /// 构造客户端。
        /// </summary>
        /// <param name="cookie">
        /// 百度网盘 Cookie。两种形态都接受：
        /// ① 整串（<c>BDUSS=xxx; STOKEN=yyy</c>）；
        /// ② 只有 BDUSS 的值（不含 <c>=</c>），此时会被包成 <c>BDUSS=xxx</c>。
        /// </param>
        /// <param name="apiBase">
        /// API 根地址。默认真实端点；指向本地 mock 服务器即可在**没有账号**的情况下
        /// 验证请求构造（surl 形态、form body、请求头）与响应解析。
        /// </param>
        public BaiduClient(string cookie, string apiBase = null)
        {
            _cookieStr = NormalizeCookie(cookie);
            _cookieValues = ParseCookie(_cookieStr);
            _apiBase = string.IsNullOrEmpty(apiBase)
                ? BaiduConstants.ApiBase
                : apiBase.TrimEnd('/');

            _handler = new HttpClientHandler
            {
                // Cookie 手工管理：不同接口要带的 Cookie 头不完全一样，
                // 交给 CookieContainer 容易被它按域过滤掉一部分（BDUSS 是 .baidu.com 的全域 Cookie，
                // 但 STOKEN/BAIDUID 未必带在同一条请求上）。
                UseCookies = false,
                AllowAutoRedirect = true,
                // 🚨 2026-12-01 真机修正：**关掉** HttpClient 自带的自动解压。
                // 百度的风控拦截页会带 Content-Encoding: gzip 头，但内容根本不是合法 gzip，
                // .NET 自动解压会直接抛 InvalidDataException（"解码时找到无效数据"），
                // 把真正的 HTTP 403 状态码盖掉 —— 用户只看到一句莫名其妙的解码错误，
                // 完全看不出"是被风控拦了"。改成手动解压（见 ReadBodyAsync），
                // 解不开就按原文用，状态码和正文照样报得出来。
                AutomaticDecompression = DecompressionMethods.None,
                MaxConnectionsPerServer = 32,
            };
            // 代理策略统一交给 NetworkOptions（默认直连），理由见该类的说明。
            NetworkOptions.ApplyTo(_handler);
            _http = new HttpClient(_handler)
            {
                Timeout = TimeSpan.FromSeconds(BaiduConstants.TimeoutSeconds),
            };
        }

        /// <summary>
        /// 规范化用户粘进来的 Cookie。
        /// <para>三种形态都接受：</para>
        /// <list type="bullet">
        /// <item><description>整串（<c>BDUSS=xxx; STOKEN=yyy</c>）—— 含分号；</description></item>
        /// <item><description>单个键值（<c>BDUSS=xxx</c> / <c>STOKEN=xxx</c>）—— 含 <c>BDUSS=</c> 或只有一个等号；</description></item>
        /// <item><description>只有 BDUSS 的值 —— 包成 <c>BDUSS=值</c>。</description></item>
        /// </list>
        /// <para>⚠️ 第三种必须能识别出「值里带 base64 补位等号」的情况
        /// （如 <c>abc==</c>）—— 否则会被当成整串 Cookie 解析，
        /// 结果 BDUSS 取不到，表现为「登录态无效」。</para>
        /// </summary>
        private static string NormalizeCookie(string raw)
        {
            string s = (raw ?? "").Trim();
            if (s.Length == 0) return "";
            if (s.StartsWith("Cookie:", StringComparison.OrdinalIgnoreCase))
                s = s.Substring("Cookie:".Length).Trim();
            if (s.Length == 0) return "";

            // 整串 Cookie：一定带分号。
            if (s.IndexOf(';') >= 0) return s;
            // 带键名：BDUSS=... 或 只有一个等号且左边是合法的 Cookie 名。
            if (s.IndexOf("BDUSS=", StringComparison.OrdinalIgnoreCase) >= 0) return s;
            int eq = s.IndexOf('=');
            if (eq > 0 && s.IndexOf('=', eq + 1) < 0 && IsCookieName(s.Substring(0, eq)))
                return s;

            // 只剩 BDUSS 的值 → 包成标准形式。
            return "BDUSS=" + s;
        }

        /// <summary>是否像一个 Cookie 名（字母数字下划线、横线）。</summary>
        private static bool IsCookieName(string name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            foreach (char c in name)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z')
                          || (c >= '0' && c <= '9') || c == '_' || c == '-';
                if (!ok) return false;
            }
            return true;
        }

        /// <summary>把 "a=1; b=2" 拆成字典（大小写不敏感）。</summary>
        private static Dictionary<string, string> ParseCookie(string cookie)
        {
            var d = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (string.IsNullOrEmpty(cookie)) return d;
            foreach (var part in cookie.Split(';'))
            {
                string p = part.Trim();
                if (p.Length == 0) continue;
                int eq = p.IndexOf('=');
                if (eq <= 0) continue;
                string k = p.Substring(0, eq).Trim();
                string v = p.Substring(eq + 1).Trim();
                if (k.Length > 0 && !d.ContainsKey(k))
                    d[k] = v;
            }
            return d;
        }

        // ---------------- IPanProvider：身份与能力 ----------------

        public PanKind Kind
        {
            get { return PanKind.Baidu; }
        }

        public string DisplayName
        {
            get { return "百度网盘"; }
        }

        public PanCapabilities Capabilities
        {
            get
            {
                return new PanCapabilities
                {
                    TransferFree = true,
                    NeedsCaptcha = false,
                    NeedsSignature = false,
                    SupportsPasscode = true,
                    SupportsSubFolder = true,
                    RequiresLogin = true,
                    Note = "免转存取链（/api/sharedownload）优先，失败自动回退到「转存到自己网盘再取链」；"
                         + "非会员账号或超大文件可能只能走转存路径。",
                };
            }
        }

        public bool IsLoggedIn
        {
            get { return !string.IsNullOrEmpty(_cookieStr); }
        }

        /// <summary>
        /// 账号昵称。校验登录态成功后由 <see cref="ValidateAsync"/> 写入。
        /// </summary>
        public string AccountName { get; set; } = "";

        /// <summary>
        /// 头像 URL。百度没有稳定的公开头像接口，取不到就是空串
        /// （界面会回退成「昵称首字」的彩色圆形头像）。
        /// </summary>
        public string AvatarUrl
        {
            get { return ""; }
        }

        /// <summary>最近一次失败的原因（成功时为空串），供界面显示。</summary>
        public string LastError
        {
            get { return _lastError ?? ""; }
        }

        /// <summary>当前使用的 Cookie 串（持久化用；调用方负责加密）。</summary>
        public string CookieStr
        {
            get { return _cookieStr; }
        }

        // ---------------- 分享：列目录 ----------------

        /// <summary>
        /// 列出分享目录。
        /// <para>百度没有「目录 fid」，目录是用**路径**定位的：
        /// 根目录传 <c>""</c> 或 <c>"/"</c>，子目录传上一层的 <c>path</c>。</para>
        /// <para>为了兼容上层按 fid 导航的用法，这里也接受 fs_id ——
        /// 会用列表时记下的 fs_id → path 映射还原成路径。</para>
        /// </summary>
        public async Task<IReadOnlyList<PanFileEntry>> ListShareAsync(
            PanShareRef shareRef, string parentFid, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");

            ShareSession session = await EnsureShareSessionAsync(shareRef, cancel).ConfigureAwait(false);
            string shortCode = BaiduConstants.NormalizeShortCode(shareRef.ShareId);
            string dir = ResolveShareDir(parentFid);
            bool isRoot = string.IsNullOrEmpty(dir) || dir == "/";

            var result = new List<PanFileEntry>();
            int page = 1;
            string lastFirstFsId = "";
            bool complete = false;

            // 根目录在建立会话时已经列过一遍，直接复用，别再打一次网络。
            if (isRoot && session.RootEntries != null && session.RootEntries.Count > 0)
            {
                foreach (var e in session.RootEntries)
                {
                    result.Add(e);
                    RememberSharePath(e.Fid, e.Token);
                }
                lastFirstFsId = session.RootEntries[0].Fid;
                page = 2;
                // 缓存的第一页已经装得下整个根目录 → 不用再翻页。
                complete = session.RootCurTotal > 0 && result.Count >= session.RootCurTotal;
            }

            while (!complete && page <= 50)
            {
                cancel.ThrowIfCancellationRequested();

                ShareListPage p = await ListSharePageAsync(session, shortCode,
                    isRoot ? null : dir, page, cancel).ConfigureAwait(false);

                if (p.Entries.Count == 0) break;

                // 服务端要是不认 page 参数，这里会拿到和上一页一模一样的内容 ——
                // 认出来就停，别把自己绕进死循环。
                string firstFsId = p.Entries[0].Fid;
                if (!string.IsNullOrEmpty(lastFirstFsId) && firstFsId == lastFirstFsId) break;
                lastFirstFsId = firstFsId;

                foreach (var e in p.Entries)
                {
                    result.Add(e);
                    RememberSharePath(e.Fid, e.Token);
                }

                if (p.CurTotal > 0 && result.Count >= p.CurTotal) break;
                if (result.Count >= BaiduConstants.MaxListEntries) break;
                page++;
            }

            return result;
        }

        /// <summary>一次 <c>/share/list</c> 响应的精简结果。</summary>
        private sealed class ShareListPage
        {
            /// <summary>分享 id（响应里的 <c>share_id</c>）。</summary>
            public string ShareId = "";

            /// <summary>分享者 uid（响应里的 <c>uk</c>）。</summary>
            public string Uk = "";

            /// <summary>分享标题（根目录那一层的路径）。</summary>
            public string Title = "";

            /// <summary>这一层一共多少条（<c>cur_total</c>）。</summary>
            public int CurTotal;

            /// <summary>本页条目。</summary>
            public List<PanFileEntry> Entries = new List<PanFileEntry>();
        }

        /// <summary>
        /// 调一次 <c>/share/list</c>。
        /// <para>
        /// 🚨 2026-12-01 真机实测：这个接口有<b>两种互斥</b>的请求形态，参数给错就拿不到想要的目录：
        /// <list type="number">
        /// <item><description><b>分享根目录</b>：<c>shorturl={22位码}</c> + <c>root=1</c>。
        ///       响应里同时带 <c>share_id</c> / <c>uk</c> / <c>title</c> / 根目录条目。</description></item>
        /// <item><description><b>分享内子目录</b>：<c>uk</c> + <c>shareid</c> + <c>dir={绝对路径}</c>，
        ///       <b>绝对不能带 root</b> —— 带了 root=1 只会退回根目录那份列表（看着像"没进去"）。
        ///       <c>dir</c> 传 <c>/</c> 会直接回 errno 2。</description></item>
        /// </list>
        /// </para>
        /// </summary>
        private async Task<ShareListPage> ListSharePageAsync(
            ShareSession session, string shortCode, string dir, int page, CancellationToken cancel)
        {
            bool isRoot = string.IsNullOrEmpty(dir) || dir == "/";

            var query = new Dictionary<string, string>
            {
                { "web", "1" },
                { "desc", isRoot ? "1" : "0" },
                { "showempty", "0" },
                { "page", page.ToString(CultureInfo.InvariantCulture) },
                { "num", BaiduConstants.PageSize.ToString(CultureInfo.InvariantCulture) },
                { "view_mode", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "channel", BaiduConstants.Channel },
                { "bdstoken", await EnsureBdstokenAsync(cancel).ConfigureAwait(false) },
                { "logid", BuildLogId(shortCode) },
            };

            if (isRoot)
            {
                // 根目录：靠 shorturl 解析短码，root=1 是这一形态的必需标记。
                query["shorturl"] = BaiduConstants.SurlForVerify(shortCode);
                query["root"] = "1";
                query["order"] = "time";
                query["newpreview"] = "1";
            }
            else
            {
                // 子目录：必须 uk + shareid + dir，且不能带 root。
                query["uk"] = session.Uk;
                query["shareid"] = session.ShareId;
                query["dir"] = dir;
                query["order"] = "name";
                query["is_from_web"] = "true";
            }

            // 有提取码的分享才需要 sekey（base64 后的 randsk）。
            if (!string.IsNullOrEmpty(session.SeKey))
                query["sekey"] = session.SeKey;

            object res = await SendAsync(HttpMethod.Get, BaiduConstants.ShareListPath,
                query, null, cancel).ConfigureAwait(false);

            int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (errno != BaiduConstants.ErrOk)
            {
                string why = BaiduConstants.DescribeErrno(errno);
                string detail = PanJson.AsString(PanJson.Get(res, "show_msg"))
                                ?? PanJson.AsString(PanJson.Get(res, "errmsg"))
                                ?? PanJson.AsString(PanJson.Get(res, "error_msg")) ?? "";
                if (!string.IsNullOrEmpty(detail) && detail != why)
                    why = why + "（" + detail + "）";
                _lastError = why;
                throw new QuarkApiException("百度分享目录读取失败：" + why, errno, null);
            }

            var result = new ShareListPage
            {
                ShareId = PanJson.AsString(PanJson.Get(res, "share_id"))
                           ?? PanJson.AsString(PanJson.Get(res, "shareid")) ?? "",
                Uk = PanJson.AsString(PanJson.Get(res, "uk")) ?? "",
                Title = PanJson.AsString(PanJson.Get(res, "title")) ?? "",
                CurTotal = PanJson.AsInt(PanJson.Get(res, "cur_total")),
            };

            var list = PanJson.AsArray(PanJson.Get(res, "list"));
            if (list == null)
            {
                // list 不是数组（个别情况下服务端会回字符串说明）→ 当成失败，
                // 但要把服务端给的原因带出来，否则用户只看到一句「读取失败」。
                string hint = PanJson.AsString(PanJson.Get(res, "list"))
                              ?? PanJson.AsString(PanJson.Get(res, "show_msg"))
                              ?? "服务端未返回文件列表";
                throw new QuarkApiException("百度分享目录读取失败：" + hint);
            }

            foreach (var it in list)
            {
                PanFileEntry entry = MapShareEntry(it);
                if (entry == null) continue;
                result.Entries.Add(entry);
            }

            _lastError = "";
            return result;
        }

        /// <summary>分享列表条目 → 统一条目模型。</summary>
        private static PanFileEntry MapShareEntry(object it)
        {
            var d = PanJson.AsDict(it);
            if (d == null) return null;

            string fsId = PanJson.AsString(PanJson.Get(d, "fs_id")) ?? "";
            string path = PanJson.AsString(PanJson.Get(d, "path")) ?? "";
            return new PanFileEntry
            {
                Fid = fsId,
                Name = PanJson.AsString(PanJson.Get(d, "server_filename")) ?? "",
                Size = PanJson.AsLong(PanJson.Get(d, "size")),
                IsDir = PanJson.AsBool(PanJson.Get(d, "isdir")),
                // path 必须留着：转存和删除都要按路径来。
                Token = path,
                Md5 = PanJson.AsString(PanJson.Get(d, "md5")),
            };
        }

        // ---------------- 分享：取直链 ----------------

        /// <summary>
        /// 取分享文件的直链。
        /// <para>先走免转存（<c>sharedownload</c>），拿不到再走「转存 + PCS」兜底。</para>
        /// </summary>
        public async Task<IReadOnlyList<DownloadLink>> GetShareDownloadLinksAsync(
            PanShareRef shareRef, IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (shareRef == null)
                throw new QuarkApiException("分享引用为空。");
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            ShareSession session = await EnsureShareSessionAsync(shareRef, cancel).ConfigureAwait(false);
            string shortCode = BaiduConstants.NormalizeShortCode(shareRef.ShareId);

            var links = new List<DownloadLink>();
            var needTransfer = new List<PanFileEntry>();

            string bdstoken = await EnsureBdstokenAsync(cancel).ConfigureAwait(false);

            // sign/timestamp 一次换好，整批文件共用：
            // ① 省掉一半请求（tplconfig 与 sharedownload 的调用次数一样多）；
            // ② 少打 tplconfig 更不容易撞百度对同一分享的请求频控。
            TplConfig tpl = await FetchTplConfigAsync(session, shortCode, bdstoken, cancel).ConfigureAwait(false);
            bool tplUsable = tpl != null && !string.IsNullOrEmpty(tpl.Sign);

            foreach (var f in files)
            {
                if (f == null) continue;
                // 目录没有直链，交给上层递归处理。
                if (f.IsDir) continue;
                cancel.ThrowIfCancellationRequested();

                DownloadLink link = null;
                if (tplUsable)
                {
                    SharedownloadResult r1 = await SharedownloadOnceAsync(session, shortCode, f,
                        tpl.Sign, tpl.Timestamp, bdstoken, cancel).ConfigureAwait(false);
                    if (r1.Kind == SharedownloadKind.Dead)
                        throw new QuarkApiException("百度分享取链失败：" + r1.Message, r1.Errno, null);
                    link = r1.Link;

                    if (link == null && r1.Kind == SharedownloadKind.Failed)
                    {
                        // 多半是 sign/timestamp 过期 → 换一次签名，把这个文件重试一遍。
                        TplConfig tpl2 = await FetchTplConfigAsync(session, shortCode, bdstoken, cancel)
                            .ConfigureAwait(false);
                        if (tpl2 != null && !string.IsNullOrEmpty(tpl2.Sign))
                        {
                            SharedownloadResult r2 = await SharedownloadOnceAsync(session, shortCode, f,
                                tpl2.Sign, tpl2.Timestamp, bdstoken, cancel).ConfigureAwait(false);
                            if (r2.Kind == SharedownloadKind.Dead)
                                throw new QuarkApiException("百度分享取链失败：" + r2.Message, r2.Errno, null);
                            link = r2.Link;
                        }
                    }
                }

                if (link != null)
                {
                    links.Add(link);
                }
                else
                {
                    // 免转存这条路走不通（非会员 / 超大文件 / 服务端要求先转存），留给兜底路径。
                    needTransfer.Add(f);
                }

                // 百度对 sharedownload 的频率敏感，逐个文件之间要隔一下。
                await Task.Delay(BaiduConstants.SharedownloadIntervalMs, cancel).ConfigureAwait(false);
            }

            if (needTransfer.Count > 0)
            {
                var fallback = await TransferAndGetLinksAsync(session, shortCode, needTransfer, cancel)
                    .ConfigureAwait(false);
                links.AddRange(fallback);
            }

            return links;
        }

        /// <summary>免转存一次查询的结果分类。</summary>
        private enum SharedownloadKind
        {
            /// <summary>拿到了直链。</summary>
            Ok,
            /// <summary>服务端明确拒绝（提取码错 / 链接失效）—— 不用再兜底，直接抛。</summary>
            Dead,
            /// <summary>本次请求失败（多半是签名过期 / 被限流）—— 换签名重试一次。</summary>
            Failed,
            /// <summary>服务端不提供直链（要转存才能下）—— 走转存兜底。</summary>
            NotSupported,
        }

        /// <summary>免转存一次查询的结果。</summary>
        private sealed class SharedownloadResult
        {
            public SharedownloadKind Kind = SharedownloadKind.Failed;
            public DownloadLink Link;
            public int Errno;
            public string Message = "";
        }

        /// <summary>
        /// 换一次取链签名：<c>GET /share/tplconfig?fields=sign,timestamp</c>。
        /// <para>拿不到就返回 null（调用方据此跳过免转存，直接走转存兜底）。</para>
        /// </summary>
        private async Task<TplConfig> FetchTplConfigAsync(
            ShareSession session, string shortCode, string bdstoken, CancellationToken cancel)
        {
            var tplQuery = new Dictionary<string, string>
            {
                { "fields", "sign,timestamp" },
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "view_mode", "1" },
                // ⚠️ 这里的 surl 是**带 1** 的 23 位码（与 share/verify、share/list 的 shorturl 不同，别写混）。
                { "surl", BaiduConstants.SurlForDownload(shortCode) },
                { "bdstoken", bdstoken },
                { "logid", BuildLogId(shortCode) },
            };
            // 官方前端会把 shareid / uk 一起带上（真机实测带上更稳）。
            if (!string.IsNullOrEmpty(session.ShareId)) tplQuery["shareid"] = session.ShareId;
            if (!string.IsNullOrEmpty(session.Uk)) tplQuery["uk"] = session.Uk;
            if (!string.IsNullOrEmpty(session.SeKey)) tplQuery["sekey"] = session.SeKey;
            object tpl = await SendAsync(HttpMethod.Get, BaiduConstants.TplConfigPath,
                tplQuery, null, cancel).ConfigureAwait(false);

            int tplErrno = PanJson.AsInt(PanJson.Get(tpl, "errno"));
            if (tplErrno != BaiduConstants.ErrOk)
            {
                // 签名都换不到 → 免转存这条路整体不可用（一般是登录态失效或风控）。
                // 不在这里抛，把机会留给转存兜底；但错误码要留着，兜底也失败时报出来。
                _lastError = "百度取链签名失败：" + BaiduConstants.DescribeErrno(tplErrno);
                return null;
            }

            string sign = PanJson.AsString(PanJson.GetPath(tpl, "data", "sign")) ?? "";
            string timestamp = PanJson.AsString(PanJson.GetPath(tpl, "data", "timestamp")) ?? "";
            if (string.IsNullOrEmpty(sign))
            {
                _lastError = "百度取链签名失败：服务端没有返回 sign。";
                return null;
            }

            return new TplConfig { Sign = sign, Timestamp = timestamp };
        }

        /// <summary>取链签名。</summary>
        private sealed class TplConfig
        {
            public string Sign = "";
            public string Timestamp = "";
        }

        /// <summary>
        /// 免转存取直链：<c>POST /api/sharedownload</c> 换 dlink。
        /// <para>百度这个接口不支持把多个 fs_id 混在一个数组里批量查，只能一个文件一次。</para>
        /// </summary>
        private async Task<SharedownloadResult> SharedownloadOnceAsync(
            ShareSession session, string shortCode, PanFileEntry file,
            string sign, string timestamp, string bdstoken, CancellationToken cancel)
        {
            var query = new Dictionary<string, string>
            {
                { "sign", sign },
                { "timestamp", timestamp },
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "bdstoken", bdstoken },
                { "clienttype", BaiduConstants.ClientType },
                { "logid", BuildLogId(shortCode) },
                // ⚠️ 官方前端这里只有 sign / timestamp 两个查询参数（其余是 axios 默认参数），
                // **不要**再塞 surl —— 实测带上也不报错，但没必要跟官方不一致。
            };

            // ⚠️ extra.sekey 的取值在公开资料里有两种写法：
            //   ① randsk 的 base64（官方前端实际用的就是它 —— 与 share/list 的 sekey 同一个值）；
            //   ② 原始 randsk。
            // 先试 ①（跟官方一致，实测能出直链），服务端不认再退到 ②，
            // 免得因为这个编码差异让整条免转存链路直接哑掉。
            var seKeyCandidates = new List<string>();
            if (!string.IsNullOrEmpty(session.SeKey)) seKeyCandidates.Add(session.SeKey);
            if (!string.IsNullOrEmpty(session.RandSk) && session.RandSk != session.SeKey)
                seKeyCandidates.Add(session.RandSk);

            // 🚨 2026-12-01 真机实测：**没有提取码的分享根本不需要 extra**，
            // 官方前端在这种情况下压根不带这个字段。
            // 以前这里候选为空 → 一次请求都没发 → 整条免转存链路直接哑掉（表现为"取不到链"）。
            if (seKeyCandidates.Count == 0)
            {
                return await SharedownloadWithSeKeyAsync(session, file, query, null, cancel)
                    .ConfigureAwait(false);
            }

            SharedownloadResult last = null;
            for (int i = 0; i < seKeyCandidates.Count; i++)
            {
                SharedownloadResult r = await SharedownloadWithSeKeyAsync(session, file, query,
                    seKeyCandidates[i], cancel).ConfigureAwait(false);
                if (r.Kind == SharedownloadKind.Ok || r.Kind == SharedownloadKind.Dead)
                    return r;
                last = r;
                // 「确定失效」（提取码错/链接失效）与「服务端要求先转存」换候选也没用，
                // 直接返回，别白白发第二次请求。
                if (r.Kind == SharedownloadKind.NotSupported)
                    return r;
            }
            return last ?? new SharedownloadResult
            {
                Kind = SharedownloadKind.Failed,
                Message = "免转存取链没有返回可用结果",
            };
        }

        /// <summary>用指定的 extra.sekey 调一次 <c>/api/sharedownload</c>。</summary>
        /// <param name="extraSeKey">
        /// 要放进 <c>extra.sekey</c> 的值；<b>传 null 表示不带 extra</b>
        /// （没有提取码的分享，官方前端就是这么发的）。
        /// </param>
        private async Task<SharedownloadResult> SharedownloadWithSeKeyAsync(
            ShareSession session, PanFileEntry file, Dictionary<string, string> query,
            string extraSeKey, CancellationToken cancel)
        {
            var form = new Dictionary<string, string>
            {
                { "encrypt", "0" },
                { "product", "share" },
                { "uk", session.Uk },
                { "primaryid", session.ShareId },
                // 🚨 2026-12-01 真机定位：fid_list 必须是**纯数字数组** <c>[fs_id]</c>，
                // 不是 <c>[{"fs_id":fs_id}]</c>。
                // 官方前端是 <c>JSON.stringify(e.fidlist)</c>（fidlist 就是 fs_id 值数组），
                // 发成对象数组服务端不认 —— 表现是 errno 2，然后被误判成"免转存不可用"，
                // 白白掉进转存兜底，而转存那条路对无提取码的分享也会失败。
                { "fid_list", FsIdArrayJson(new[] { file.Fid }) },
                // path_list 官方前端也会带（分享内子目录的文件，路径是绝对路径）。
                { "path_list", PanJson.Serialize(new[] { file.Token ?? "" }) },
            };

            if (!string.IsNullOrEmpty(extraSeKey))
                form["extra"] = PanJson.Serialize(new Dictionary<string, object> { { "sekey", extraSeKey } });

            object res = await SendAsync(HttpMethod.Post, BaiduConstants.SharedownloadPath,
                query, form, cancel).ConfigureAwait(false);

            int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (errno != BaiduConstants.ErrOk)
            {
                string why = BaiduConstants.DescribeErrno(errno);

                // 提取码错 / 链接失效这类是**确定失败**，不用再兜底转存。
                if (errno == BaiduConstants.ErrPasscodeWrong
                    || errno == BaiduConstants.ErrShareInvalid
                    || errno == BaiduConstants.ErrPageExpired)
                {
                    return new SharedownloadResult
                    {
                        Kind = SharedownloadKind.Dead,
                        Errno = errno,
                        Message = why,
                    };
                }

                // 其余错误码（额度限制、风控、签名过期…）：先当「本次失败」，
                // 让调用方换一次签名重试；仍不行再走转存兜底。
                return new SharedownloadResult
                {
                    Kind = SharedownloadKind.Failed,
                    Errno = errno,
                    Message = why,
                };
            }

            object listObj = PanJson.Get(res, "list");
            var arr = PanJson.AsArray(listObj);
            if (arr == null)
            {
                // list 是**字符串**而不是数组 —— 这是百度的经典返回：
                // 「此文件大小超过可获取限制，需要保存到网盘后下载」。
                // 不是错误，交给转存兜底。
                return new SharedownloadResult
                {
                    Kind = SharedownloadKind.NotSupported,
                    Errno = errno,
                    Message = "服务端要求先转存到网盘才能下载",
                };
            }

            if (arr.Length == 0)
            {
                return new SharedownloadResult
                {
                    Kind = SharedownloadKind.NotSupported,
                    Errno = errno,
                    Message = "服务端没有返回这个文件的直链",
                };
            }

            var first = PanJson.AsDict(arr[0]);
            if (first == null)
            {
                return new SharedownloadResult
                {
                    Kind = SharedownloadKind.NotSupported,
                    Errno = errno,
                    Message = "服务端返回的文件记录无法解析",
                };
            }

            string dlink = PanJson.AsString(PanJson.Get(first, "dlink")) ?? "";
            if (string.IsNullOrEmpty(dlink))
            {
                // dlink 为空同样要回退到转存路径。
                return new SharedownloadResult
                {
                    Kind = SharedownloadKind.NotSupported,
                    Errno = errno,
                    Message = "服务端没有下发 dlink",
                };
            }

            string name = PanJson.AsString(PanJson.Get(first, "server_filename"));
            if (string.IsNullOrEmpty(name)) name = file.Name;

            long size = PanJson.AsLong(PanJson.Get(first, "size"));
            if (size <= 0) size = file.Size;

            return new SharedownloadResult
            {
                Kind = SharedownloadKind.Ok,
                Errno = errno,
                Link = new DownloadLink
                {
                    Fid = file.Fid,
                    DownloadUrl = dlink,
                    Name = name,
                    Size = size,
                    Md5 = PanJson.AsString(PanJson.Get(first, "md5")) ?? file.Md5,
                    // 免转存没有转存副本 → 不产生 StoredId。
                    StoredId = "",
                },
            };
        }

        /// <summary>
        /// 转存兜底：把文件转存到 <c>/apps/GeZi/{短码}</c>，再用 PCS 接口换直链。
        /// <para>转存产生的副本 id 会写进 <see cref="DownloadLink.StoredId"/>，
        /// 路径记在内存字典里，供 <see cref="CleanupStoredAsync"/> 清理。</para>
        /// </summary>
        private async Task<List<DownloadLink>> TransferAndGetLinksAsync(
            ShareSession session, string shortCode, List<PanFileEntry> files, CancellationToken cancel)
        {
            string bdstoken = await EnsureBdstokenAsync(cancel).ConfigureAwait(false);
            string saveDir = BaiduConstants.TransferDirRoot + "/" + shortCode;

            var ids = new List<string>();
            // 与 ids 严格平行的源文件列表：转存返回的新 fs_id 按请求顺序对应，
            // 若这里用 files[i] 索引，遇到空 Fid 的条目就会整体错位一格，
            // 结果是「A 文件拿到 B 文件的直链」—— 极难排查。
            var srcFiles = new List<PanFileEntry>();
            foreach (var f in files)
            {
                if (f == null || string.IsNullOrEmpty(f.Fid)) continue;
                ids.Add(f.Fid);
                srcFiles.Add(f);
            }
            if (ids.Count == 0)
                return new List<DownloadLink>();

            var form = new Dictionary<string, string>
            {
                { "path", saveDir },
                { "fsidlist", FsIdArrayJson(ids) },
                { "password", "" },
            };
            var query = new Dictionary<string, string>
            {
                { "shareid", session.ShareId },
                { "from", session.Uk },
                { "bdstoken", bdstoken },
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "logid", BuildLogId(shortCode) },
            };
            // 有提取码的分享才需要 sekey。
            if (!string.IsNullOrEmpty(session.SeKey)) query["sekey"] = session.SeKey;

            object res = await SendAsync(HttpMethod.Post, BaiduConstants.ShareTransferPath,
                query, form, cancel).ConfigureAwait(false);

            int transferErrno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (transferErrno != BaiduConstants.ErrOk)
            {
                string why = BaiduConstants.DescribeErrno(transferErrno);
                string detail = PanJson.AsString(PanJson.Get(res, "errmsg"))
                                ?? PanJson.AsString(PanJson.Get(res, "show_msg")) ?? "";
                if (!string.IsNullOrEmpty(detail) && detail != why)
                    why = why + "（" + detail + "）";

                // 🚨 2026-12-01 真机：转存这条路对「没有提取码的分享」经常直接 errno 2 ——
                // 它要分享的 sekey（网页端是从分享页的 BDCLND cookie 拿的），
                // 我们只有账号 Cookie、拿不到那个值。
                // 所以这里要说清楚是**哪条路**出的问题，别让用户以为"链接坏了"。
                string hint = string.IsNullOrEmpty(session.SeKey)
                    ? "。转存兜底需要这个分享的 sekey（网页端从分享页的 BDCLND 取），"
                    + "拿不到时只有转存这一条路不可用；免转存路径不受影响"
                    : "";
                _lastError = why;
                throw new QuarkApiException("百度转存失败：" + why + hint, transferErrno, null);
            }

            var transferred = PanJson.AsArray(PanJson.GetPath(res, "extra", "list"));
            if (transferred == null || transferred.Length == 0)
                throw new QuarkApiException("百度转存没有返回文件列表（转存结果未知）。");

            // 转存后的新 fs_id（与请求顺序一一对应）。
            var newIds = new List<string>();
            foreach (var it in transferred)
            {
                string nid = PanJson.AsString(PanJson.Get(it, "fs_id")) ?? "";
                if (!string.IsNullOrEmpty(nid)) newIds.Add(nid);
            }
            if (newIds.Count == 0)
                throw new QuarkApiException("百度转存没有返回新的文件 id。");

            // 用 PCS 接口换直链（这一步在 LinkSwift 里带 access_token，我们没有 OAuth token，
            // 只能带 Cookie；服务端不给权限时会回 -6，这里会转成可读的错误）。
            object metas = await FetchFileMetasAsync(newIds, bdstoken, cancel).ConfigureAwait(false);
            var metaList = PanJson.AsArray(PanJson.Get(metas, "list")) ?? new object[0];

            var links = new List<DownloadLink>();
            for (int i = 0; i < newIds.Count && i < metaList.Length; i++)
            {
                var m = PanJson.AsDict(metaList[i]);
                if (m == null) continue;

                string dlink = PanJson.AsString(PanJson.Get(m, "dlink")) ?? "";
                if (string.IsNullOrEmpty(dlink)) continue;

                string newId = newIds[i];
                string name = PanJson.AsString(PanJson.Get(m, "server_filename")) ?? "";
                if (string.IsNullOrEmpty(name) && i < srcFiles.Count) name = srcFiles[i].Name;

                long size = PanJson.AsLong(PanJson.Get(m, "size"));
                if (size <= 0 && i < srcFiles.Count) size = srcFiles[i].Size;

                // 记录转存副本的完整路径（清理时按路径删）。
                string fullPath = saveDir + "/" + (string.IsNullOrEmpty(name) ? newId : name);
                RememberOwnPath(newId, fullPath);

                links.Add(new DownloadLink
                {
                    Fid = i < srcFiles.Count ? srcFiles[i].Fid : newId,
                    DownloadUrl = dlink,
                    Name = name,
                    Size = size,
                    Md5 = PanJson.AsString(PanJson.Get(m, "md5")),
                    // StoredId = 转存后的新 fs_id：上层用它记账，下载结束后回来清理。
                    StoredId = newId,
                });
            }

            if (links.Count == 0)
                throw new QuarkApiException("百度转存后没能取得直链（PCS 接口未返回 dlink）。");

            return links;
        }

        /// <summary>
        /// PCS 文件元信息（带 dlink）：<c>/rest/2.0/xpan/multimedia?method=filemetas</c>。
        /// </summary>
        private async Task<object> FetchFileMetasAsync(
            List<string> fsIds, string bdstoken, CancellationToken cancel)
        {
            var query = new Dictionary<string, string>
            {
                { "method", "filemetas" },
                { "dlink", "1" },
                { "fsids", FsIdListJson(fsIds, "fsid") },
                { "target", "" },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "bdstoken", bdstoken },
            };
            object res = await SendAsync(HttpMethod.Get, BaiduConstants.XpanMultimediaPath,
                query, null, cancel).ConfigureAwait(false);

            int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (errno == BaiduConstants.ErrUnauthorized)
            {
                // 这个 PCS 接口在 LinkSwift 里是带 OAuth access_token 的；
                // 我们只有 Cookie，服务端不给权限时会回 -6。别静默吞掉 ——
                // 静默失败会表现为「转存成功但下不了」，用户完全不知道原因。
                throw new QuarkApiException(
                    "百度直链接口要求 access_token（OAuth），Cookie 方式取链失败"
                    + "（errno=-6）；这条分享只能走免转存路径，或改用带 access_token 的账号。",
                    errno, null);
            }
            ThrowIfErrno(res, "百度文件信息查询");
            return res;
        }

        // ---------------- 自己网盘 ----------------

        /// <summary>取自己网盘内文件的直链（PCS filemetas，与转存兜底同一套接口）。</summary>
        public async Task<IReadOnlyList<DownloadLink>> GetOwnDownloadLinksAsync(
            IList<PanFileEntry> files, CancellationToken cancel = default)
        {
            if (files == null || files.Count == 0)
                return new List<DownloadLink>();

            var ids = new List<string>();
            foreach (var f in files)
            {
                if (f != null && !string.IsNullOrEmpty(f.Fid)) ids.Add(f.Fid);
            }
            if (ids.Count == 0)
                return new List<DownloadLink>();

            string bdstoken = await EnsureBdstokenAsync(cancel).ConfigureAwait(false);
            object res = await FetchFileMetasAsync(ids, bdstoken, cancel).ConfigureAwait(false);
            var list = PanJson.AsArray(PanJson.Get(res, "list")) ?? new object[0];

            var links = new List<DownloadLink>();
            for (int i = 0; i < list.Length; i++)
            {
                var m = PanJson.AsDict(list[i]);
                if (m == null) continue;

                string dlink = PanJson.AsString(PanJson.Get(m, "dlink")) ?? "";
                if (string.IsNullOrEmpty(dlink)) continue;

                string fsId = PanJson.AsString(PanJson.Get(m, "fs_id")) ?? "";
                string name = PanJson.AsString(PanJson.Get(m, "server_filename")) ?? "";
                if (string.IsNullOrEmpty(name) && i < files.Count) name = files[i].Name;

                long size = PanJson.AsLong(PanJson.Get(m, "size"));
                if (size <= 0 && i < files.Count) size = files[i].Size;

                links.Add(new DownloadLink
                {
                    Fid = fsId,
                    DownloadUrl = dlink,
                    Name = name,
                    Size = size,
                    Md5 = PanJson.AsString(PanJson.Get(m, "md5")),
                    // 自己网盘的文件不需要清理。
                    StoredId = "",
                });
            }
            return links;
        }

        /// <summary>
        /// 列出自己网盘的某个目录。
        /// <para><paramref name="parentId"/> 传路径，根目录传 <c>"/"</c>；
        /// 也接受 fs_id（用列表时记下的映射还原）。</para>
        /// </summary>
        public async Task<IReadOnlyList<QuarkFileEntry>> ListOwnDirAsync(
            string parentId, CancellationToken cancel = default)
        {
            string dir = ResolveOwnDir(parentId);
            string bdstoken = await EnsureBdstokenAsync(cancel).ConfigureAwait(false);

            var query = new Dictionary<string, string>
            {
                { "method", "list" },
                { "showempty", "1" },
                { "dir", dir },
                { "order", "name" },
                { "desc", "0" },
                { "start", "0" },
                { "limit", BaiduConstants.PageSize.ToString(CultureInfo.InvariantCulture) },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "bdstoken", bdstoken },
            };
            object res = await SendAsync(HttpMethod.Get, BaiduConstants.XpanFilePath,
                query, null, cancel).ConfigureAwait(false);
            ThrowIfErrno(res, "百度网盘目录读取");

            var list = PanJson.AsArray(PanJson.Get(res, "list"));
            var result = new List<QuarkFileEntry>();
            if (list == null) return result;

            foreach (var it in list)
            {
                var d = PanJson.AsDict(it);
                if (d == null) continue;

                string fsId = PanJson.AsString(PanJson.Get(d, "fs_id")) ?? "";
                string path = PanJson.AsString(PanJson.Get(d, "path")) ?? "";
                if (!string.IsNullOrEmpty(fsId) && !string.IsNullOrEmpty(path))
                    RememberOwnPath(fsId, path);

                result.Add(new QuarkFileEntry
                {
                    Fid = fsId,
                    Name = PanJson.AsString(PanJson.Get(d, "server_filename")) ?? "",
                    Size = PanJson.AsLong(PanJson.Get(d, "size")),
                    IsDir = PanJson.AsBool(PanJson.Get(d, "isdir")),
                    Token = path,
                });
            }
            return result;
        }

        /// <summary>查自己网盘的容量用量。</summary>
        public async Task<PanSpaceInfo> GetSpaceAsync(CancellationToken cancel = default)
        {
            var query = new Dictionary<string, string>
            {
                { "checkfree", "1" },
                { "checkexpire", "1" },
            };
            object res = await SendAsync(HttpMethod.Get, BaiduConstants.QuotaPath,
                query, null, cancel).ConfigureAwait(false);
            ThrowIfErrno(res, "百度容量查询");

            return new PanSpaceInfo
            {
                Total = PanJson.AsLong(PanJson.Get(res, "total")),
                Used = PanJson.AsLong(PanJson.Get(res, "used")),
            };
        }

        /// <summary>
        /// 校验登录态并取昵称。
        /// <para>用 <c>/api/quota</c> 判断 Cookie 是否还有效；
        /// 昵称从 <c>templatevariable</c> 拿，拿不到就返回兜底名。</para>
        /// </summary>
        public async Task<(bool ok, string nick)> ValidateAsync(CancellationToken cancel = default)
        {
            if (string.IsNullOrEmpty(_cookieStr))
            {
                _lastError = "缺少百度 Cookie（BDUSS）。";
                return (false, "");
            }

            try
            {
                var query = new Dictionary<string, string> { { "checkfree", "1" } };
                object res = await SendAsync(HttpMethod.Get, BaiduConstants.QuotaPath,
                    query, null, cancel).ConfigureAwait(false);

                int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
                if (errno != BaiduConstants.ErrOk)
                {
                    _lastError = "百度登录态校验失败：" + BaiduConstants.DescribeErrno(errno);
                    return (false, "");
                }

                string nick = "";
                try
                {
                    nick = await FetchUsernameAsync(cancel).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 昵称拿不到不影响「是否登录」的结论，只是显示得糙一点。
                    nick = "";
                }
                if (string.IsNullOrEmpty(nick)) nick = "百度网盘用户";

                AccountName = nick;
                _lastError = "";
                return (true, nick);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastError = "百度登录态校验失败：" + (ex.Message ?? "");
                return (false, "");
            }
        }

        // ---------------- 清理与删除 ----------------

        /// <summary>
        /// 清理「为了取直链而转存」的副本。
        /// <para>⚠️ 必须等**下载结束**之后才调用：直链是 CDN 回源模式，
        /// 源文件一删，正在下的分片会全部回源失败（503 洪泛 + 速度掉到 1MB/s 以下）。</para>
        /// <para>失败只记 <see cref="LastError"/>，不抛异常 ——
        /// 这是「下载完顺手清理」的收尾动作，清理失败不该把已完成的任务标成失败。</para>
        /// </summary>
        public async Task CleanupStoredAsync(IList<string> storedIds, CancellationToken cancel = default)
        {
            if (storedIds == null || storedIds.Count == 0)
                return;

            try
            {
                // 两条路都试：先按路径删（转存副本的路径是已知的），
                // 路径删不掉（文件已被改名/移走）再按 fs_id 删一次。
                string error = await DeleteInternalAsync(storedIds, cancel).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(error))
                    _lastError = "清理转存副本失败：" + error;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _lastError = "清理转存副本失败：" + (ex.Message ?? "");
            }
        }

        /// <summary>
        /// 删除用户自己网盘里的文件（进回收站）。
        /// <para>先用 filemanager 按路径删；只有 fs_id 的情况再试
        /// <c>/rest/2.0/xpan/file?method=delete</c>。两个都失败才抛异常 ——
        /// 这是**用户主动删自己的文件**，失败必须让界面知道。</para>
        /// </summary>
        public async Task DeleteFilesAsync(IList<string> fileIds, CancellationToken cancel = default)
        {
            if (fileIds == null || fileIds.Count == 0)
                return;

            string error = await DeleteInternalAsync(fileIds, cancel).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(error))
            {
                _lastError = "百度删除失败：" + error;
                throw new QuarkApiException(_lastError);
            }
            _lastError = "";
        }

        /// <summary>
        /// 删除的公共实现：能查到路径的按路径删，其余按 fs_id 删。
        /// <para>返回空串表示成功；返回非空表示失败原因（两条路都失败时的合并文案）。</para>
        /// <para>⚠️ 路径与 fs_id 是**同一批文件**的两种定位方式：
        /// 路径删失败（文件被改名/移走）时还要按 fs_id 再试一次，
        /// 否则「路径失效」会被误判成「删除失败」，文件就永远留在网盘里。</para>
        /// </summary>
        private async Task<string> DeleteInternalAsync(IList<string> ids, CancellationToken cancel)
        {
            var byPath = new List<string>();
            var byFsId = new List<string>();
            lock (_lock)
            {
                foreach (var id in ids)
                {
                    if (string.IsNullOrEmpty(id)) continue;
                    string path;
                    if (_ownPathByFsId.TryGetValue(id, out path) && !string.IsNullOrEmpty(path))
                        byPath.Add(path);
                    else
                        byFsId.Add(id);
                }
            }

            string pathError = "";
            if (byPath.Count > 0)
            {
                try
                {
                    await DeleteByPathAsync(byPath, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    pathError = ex.Message ?? "";
                    // 路径删不掉 → 这些 id 还能按 fs_id 删，补进兜底集合。
                    foreach (var id in ids)
                    {
                        if (string.IsNullOrEmpty(id)) continue;
                        if (!byFsId.Contains(id)) byFsId.Add(id);
                    }
                }
            }

            string fsIdError = "";
            if (byFsId.Count > 0)
            {
                try
                {
                    await DeleteByFsIdsAsync(byFsId, cancel).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    fsIdError = ex.Message ?? "";
                }
            }

            if (!string.IsNullOrEmpty(pathError) && !string.IsNullOrEmpty(fsIdError))
                return pathError + " / " + fsIdError;
            if (!string.IsNullOrEmpty(pathError)) return pathError;
            if (!string.IsNullOrEmpty(fsIdError)) return fsIdError;
            return "";
        }

        /// <summary>按路径删除（<c>/api/filemanager?opera=delete</c>）。</summary>
        private async Task DeleteByPathAsync(List<string> paths, CancellationToken cancel)
        {
            var payload = new List<Dictionary<string, object>>();
            foreach (var p in paths)
                payload.Add(new Dictionary<string, object> { { "path", p } });

            var form = new Dictionary<string, string>
            {
                { "filelist", PanJson.Serialize(payload) },
            };
            var query = new Dictionary<string, string>
            {
                { "opera", "delete" },
                { "async", "1" },
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "bdstoken", await EnsureBdstokenAsync(cancel).ConfigureAwait(false) },
                { "logid", BuildLogId("") },
            };

            object res = await SendAsync(HttpMethod.Post, BaiduConstants.FileManagerPath,
                query, form, cancel).ConfigureAwait(false);
            ThrowIfErrno(res, "百度删除");

            lock (_lock)
            {
                foreach (var p in paths)
                {
                    var dead = new List<string>();
                    foreach (var kv in _ownPathByFsId)
                    {
                        if (kv.Value == p) dead.Add(kv.Key);
                    }
                    foreach (var k in dead) _ownPathByFsId.Remove(k);
                }
            }
        }

        /// <summary>按 fs_id 删除（<c>/rest/2.0/xpan/file?method=delete</c>）。</summary>
        private async Task DeleteByFsIdsAsync(List<string> fsIds, CancellationToken cancel)
        {
            var form = new Dictionary<string, string>
            {
                { "fsids", FsIdArrayJson(fsIds) },
            };
            var query = new Dictionary<string, string>
            {
                { "method", "delete" },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "bdstoken", await EnsureBdstokenAsync(cancel).ConfigureAwait(false) },
                { "logid", BuildLogId("") },
            };

            object res = await SendAsync(HttpMethod.Post, BaiduConstants.XpanFilePath,
                query, form, cancel).ConfigureAwait(false);
            ThrowIfErrno(res, "百度删除");

            lock (_lock)
            {
                foreach (var id in fsIds) _ownPathByFsId.Remove(id);
            }
        }

        // ---------------- 探测 ----------------

        /// <summary>
        /// 轻量探测分享还有没有效：**只列一次分享根目录**，不展开子目录。
        /// <para>三态语义：服务端明确说链接无效/提取码错 → <see cref="ShareProbeStatus.Invalid"/>；
        /// 网络故障/超时 → <see cref="ShareProbeStatus.Unknown"/>，
        /// <b>绝不</b>把网络故障当成失效。</para>
        /// </summary>
        public async Task<ShareProbeResult> ProbeShareAsync(
            PanShareRef shareRef, CancellationToken cancel = default)
        {
            if (shareRef == null || string.IsNullOrEmpty(shareRef.ShareId))
                return new ShareProbeResult { Status = ShareProbeStatus.Unknown, Reason = "分享 ID 为空" };

            try
            {
                // 探测必须走网络，不能吃缓存 —— 缓存命中说明「上次能开」，
                // 而用户要问的是「现在还能不能开」。
                await InitShareSessionAsync(shareRef, cancel).ConfigureAwait(false);
                return new ShareProbeResult { Status = ShareProbeStatus.Alive };
            }
            catch (QuarkApiException ex)
            {
                // 只有**带 errno 的业务错误**才能判定分享状态。
                // 网络故障、超时、HTTP 5xx 都没有 errno —— 它们一律是「判断不了」，
                // 绝不能当成「链接已失效」（否则用户会以为分享被删了）。
                int errno = ExErrno(ex);
                if (errno == BaiduConstants.ErrPasscodeWrong)
                {
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Invalid,
                        Reason = "提取码不对",
                    };
                }
                if (errno == BaiduConstants.ErrShareInvalid
                    || errno == BaiduConstants.ErrPageExpired)
                {
                    return new ShareProbeResult
                    {
                        Status = ShareProbeStatus.Invalid,
                        Reason = "链接已失效",
                    };
                }

                // 其余情况：可能是登录态过期、限流、网络故障 —— 都判断不了。
                string reason;
                if (errno != int.MinValue)
                {
                    reason = ex.Message ?? "百度接口返回错误";
                }
                else if (ex.HttpStatus.HasValue)
                {
                    reason = "百度接口返回 HTTP " + ex.HttpStatus.Value;
                }
                else
                {
                    reason = "网络没通，暂时判断不了";
                }
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = reason,
                };
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception)
            {
                // 网络故障、TLS 失败等 —— **不能**当失效。
                return new ShareProbeResult
                {
                    Status = ShareProbeStatus.Unknown,
                    Reason = "网络没通，暂时判断不了",
                };
            }
        }

        // ---------------- 内部：分享凭证 ----------------

        /// <summary>一次分享的会话凭证。</summary>
        private sealed class ShareSession
        {
            /// <summary>分享 id（<c>/share/list</c> 响应里的 <c>share_id</c>）。</summary>
            public string ShareId = "";

            /// <summary>分享者 uid（<c>/share/list</c> 响应里的 <c>uk</c>）。</summary>
            public string Uk = "";

            /// <summary>分享标题。</summary>
            public string Title = "";

            /// <summary>随机密钥（<c>/share/verify</c> 返回的 randsk，有提取码的分享才有）。</summary>
            public string RandSk = "";

            /// <summary>randsk 的 base64（列目录 / 取链要用的 sekey）。</summary>
            public string SeKey = "";

            /// <summary>分享根目录第一页的条目（建立会话时顺带列出来的，缓存下来省一次请求）。</summary>
            public List<PanFileEntry> RootEntries = new List<PanFileEntry>();

            /// <summary>根目录一共有多少条（<c>cur_total</c>）。</summary>
            public int RootCurTotal;
        }

        /// <summary>拿（并缓存）分享会话。</summary>
        private async Task<ShareSession> EnsureShareSessionAsync(
            PanShareRef shareRef, CancellationToken cancel)
        {
            string shortCode = BaiduConstants.NormalizeShortCode(shareRef.ShareId);
            if (string.IsNullOrEmpty(shortCode))
                throw new QuarkApiException("百度分享 ID 为空。");

            lock (_lock)
            {
                ShareSession cached;
                if (_sessions.TryGetValue(shortCode, out cached))
                    return cached;
            }

            ShareSession session = await InitShareSessionAsync(shareRef, cancel).ConfigureAwait(false);
            lock (_lock)
            {
                _sessions[shortCode] = session;
            }
            return session;
        }

        /// <summary>
        /// 建立分享会话：校验提取码（可选）→ 列一次分享根目录，拿到 shareid / uk。
        /// <para>
        /// 🚨 2026-12-01 真机重构：老实现的 <c>/share/init</c> **已被百度风控硬拦**
        /// （浏览器同源 fetch 直接 "Failed to fetch"，连状态码都拿不到），
        /// 现在的分享页只调 <c>/share/list</c>。
        /// 所以这里改成：<b>直接拿分享根目录列表当会话凭据来源</b> ——
        /// 它的响应里本来就带着 <c>share_id</c> / <c>uk</c> / <c>title</c>，
        /// 顺带还把链接有效性验掉了。
        /// </para>
        /// </summary>
        private async Task<ShareSession> InitShareSessionAsync(PanShareRef shareRef, CancellationToken cancel)
        {
            string shortCode = BaiduConstants.NormalizeShortCode(shareRef.ShareId);
            string passcode = (shareRef.Passcode ?? "").Trim();

            var session = new ShareSession();

            // ① 有提取码才需要先校验：拿 randsk → base64 → sekey。
            if (passcode.Length > 0)
            {
                session.RandSk = await VerifyPasscodeAsync(shortCode, passcode, cancel).ConfigureAwait(false);
                session.SeKey = BaiduConstants.BuildSeKey(session.RandSk);
            }

            // ② 列一次分享根目录：验链接有效性 + 拿 shareid / uk + 拿根目录条目。
            ShareListPage root = await ListSharePageAsync(session, shortCode, null, 1, cancel)
                .ConfigureAwait(false);

            session.ShareId = root.ShareId;
            session.Uk = root.Uk;
            session.Title = root.Title;
            session.RootEntries = root.Entries;
            session.RootCurTotal = root.CurTotal;

            if (string.IsNullOrEmpty(session.ShareId) || string.IsNullOrEmpty(session.Uk))
                throw new QuarkApiException("百度分享信息不完整（服务端没有返回 shareid / uk）。");

            // 根目录条目记进 fs_id → 路径表，进子目录时才能按路径定位。
            foreach (var e in session.RootEntries)
                RememberSharePath(e.Fid, e.Token);

            return session;
        }

        /// <summary>
        /// 校验提取码：<c>POST /share/verify?surl={22位码}</c>。
        /// <para>成功返回 randsk；后面要把它 base64 成 sekey 带上。</para>
        /// </summary>
        private async Task<string> VerifyPasscodeAsync(
            string shortCode, string passcode, CancellationToken cancel)
        {
            var form = new Dictionary<string, string>
            {
                { "pwd", passcode },
                { "vcode", "" },
                { "vcode_str", "" },
                { "channel", BaiduConstants.Channel },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "logid", BuildLogId(shortCode) },
            };
            var query = new Dictionary<string, string>
            {
                { "surl", BaiduConstants.SurlForVerify(shortCode) },
            };

            object res = await SendAsync(HttpMethod.Post, BaiduConstants.ShareVerifyPath,
                query, form, cancel).ConfigureAwait(false);

            int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (errno != BaiduConstants.ErrOk)
            {
                string why = BaiduConstants.DescribeErrno(errno);
                string detail = PanJson.AsString(PanJson.Get(res, "show_msg"))
                                ?? PanJson.AsString(PanJson.Get(res, "errmsg")) ?? "";
                if (!string.IsNullOrEmpty(detail) && detail != why)
                    why = why + "（" + detail + "）";
                _lastError = why;
                throw new QuarkApiException("百度分享提取码校验失败：" + why, errno, null);
            }

            string randsk = PanJson.AsString(PanJson.Get(res, "randsk")) ?? "";
            if (string.IsNullOrEmpty(randsk))
                throw new QuarkApiException("百度分享提取码校验返回的数据不完整（缺少 randsk）。");

            _lastError = "";
            return randsk;
        }

        // ---------------- 内部：bdstoken / 昵称 ----------------

        /// <summary>
        /// 取 bdstoken（进程内缓存）。
        /// <para>优先从 Cookie 的 <c>BDCLND</c> 里解析（URL 解码后取前 4 位）；
        /// 取不到再调 <c>/api/templatevariable</c> 拿。</para>
        /// </summary>
        private async Task<string> EnsureBdstokenAsync(CancellationToken cancel)
        {
            lock (_lock)
            {
                if (!string.IsNullOrEmpty(_bdstoken)) return _bdstoken;
            }

            string fromCookie = TryBdstokenFromCookie();
            if (!string.IsNullOrEmpty(fromCookie))
            {
                lock (_lock) { _bdstoken = fromCookie; }
                return fromCookie;
            }

            await _bdstokenGate.WaitAsync(cancel).ConfigureAwait(false);
            try
            {
                lock (_lock)
                {
                    if (!string.IsNullOrEmpty(_bdstoken)) return _bdstoken;
                }

                var query = new Dictionary<string, string>
                {
                    { "fields", "[\"bdstoken\",\"username\"]" },
                    { "web", "1" },
                    { "app_id", BaiduConstants.AppId },
                    { "clienttype", BaiduConstants.ClientType },
                    { "logid", BuildLogId("") },
                };
                object res = await SendAsync(HttpMethod.Get, BaiduConstants.TemplateVariablePath,
                    query, null, cancel).ConfigureAwait(false);

                string token = BaiduConstants.ReadTemplateValue(res, "bdstoken");
                if (string.IsNullOrEmpty(token))
                {
                    int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
                    throw new QuarkApiException("取不到 bdstoken（errno=" + errno
                        + "）；请确认 Cookie 里有 BDUSS 且未过期。", errno, null);
                }

                lock (_lock) { _bdstoken = token; }
                return token;
            }
            finally
            {
                try { _bdstokenGate.Release(); } catch { }
            }
        }

        /// <summary>从 Cookie 的 BDCLND 里解析 bdstoken（URL 解码后前 4 位）。</summary>
        private string TryBdstokenFromCookie()
        {
            string raw;
            lock (_lock)
            {
                if (!_cookieValues.TryGetValue("BDCLND", out raw)) return "";
            }
            if (string.IsNullOrEmpty(raw)) return "";

            string decoded;
            try
            {
                decoded = Uri.UnescapeDataString(raw);
            }
            catch (Exception)
            {
                decoded = raw;
            }
            if (decoded.Length < 4) return "";
            return decoded.Substring(0, 4);
        }

        /// <summary>取用户名（拿不到返回空串）。</summary>
        private async Task<string> FetchUsernameAsync(CancellationToken cancel)
        {
            var query = new Dictionary<string, string>
            {
                { "fields", "[\"bdstoken\",\"username\"]" },
                { "web", "1" },
                { "app_id", BaiduConstants.AppId },
                { "clienttype", BaiduConstants.ClientType },
                { "logid", BuildLogId("") },
            };
            object res = await SendAsync(HttpMethod.Get, BaiduConstants.TemplateVariablePath,
                query, null, cancel).ConfigureAwait(false);
            return BaiduConstants.ReadTemplateValue(res, "username");
        }

        // ---------------- 内部：路径 / 工具 ----------------

        /// <summary>
        /// 把上层传来的「目录 id」还原成分享里的目录路径。
        /// <para>优先当路径用（以 <c>/</c> 开头）；否则当成 fs_id，用列表时记下的映射还原。</para>
        /// </summary>
        private string ResolveShareDir(string parentFid)
        {
            if (string.IsNullOrEmpty(parentFid)) return "/";
            string p = parentFid.Trim();
            if (p == "0") return "/";
            if (p.StartsWith("/", StringComparison.Ordinal)) return p;

            lock (_lock)
            {
                string path;
                if (_sharePathByFsId.TryGetValue(p, out path) && !string.IsNullOrEmpty(path))
                    return path;
            }
            // 认不出来就当路径直接用（服务端会给出明确错误，比在这里瞎猜好）。
            return p;
        }

        /// <summary>把上层传来的「目录 id」还原成自己网盘的目录路径。</summary>
        private string ResolveOwnDir(string parentId)
        {
            if (string.IsNullOrEmpty(parentId)) return "/";
            string p = parentId.Trim();
            if (p == "0") return "/";
            if (p.StartsWith("/", StringComparison.Ordinal)) return p;

            lock (_lock)
            {
                string path;
                if (_ownPathByFsId.TryGetValue(p, out path) && !string.IsNullOrEmpty(path))
                    return path;
            }
            return p;
        }

        private void RememberSharePath(string fsId, string path)
        {
            if (string.IsNullOrEmpty(fsId) || string.IsNullOrEmpty(path)) return;
            lock (_lock) { _sharePathByFsId[fsId] = path; }
        }

        private void RememberOwnPath(string fsId, string path)
        {
            if (string.IsNullOrEmpty(fsId) || string.IsNullOrEmpty(path)) return;
            lock (_lock) { _ownPathByFsId[fsId] = path; }
        }

        /// <summary>logid：base64(BAIDUID)，取不到 BAIDUID 就用短码顶上。</summary>
        private string BuildLogId(string shortCode)
        {
            string baiduid;
            lock (_lock)
            {
                if (!_cookieValues.TryGetValue("BAIDUID", out baiduid)) baiduid = "";
            }
            return BaiduConstants.BuildLogId(baiduid, shortCode);
        }

        /// <summary>当前 Unix 秒（share/list 的 t 参数）。</summary>
        private static string UnixNow()
        {
            long ts = (long)(DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
            return ts.ToString(CultureInfo.InvariantCulture);
        }

        /// <summary>
        /// 把 fs_id 列表拼成 JSON 数组：<c>[{"fs_id":123},{"fs_id":456}]</c>。
        /// <para>fs_id 是数字，必须以**数字**形态进 JSON（带引号服务端不认）。</para>
        /// </summary>
        private static string FsIdListJson(IEnumerable<string> ids, string key)
        {
            var payload = new List<Dictionary<string, object>>();
            foreach (var id in ids)
            {
                payload.Add(new Dictionary<string, object> { { key, FsIdNumber(id) } });
            }
            return PanJson.Serialize(payload);
        }

        /// <summary>把 fs_id 列表拼成 JSON 数组：<c>[123,456]</c>。</summary>
        private static string FsIdArrayJson(IEnumerable<string> ids)
        {
            var payload = new List<object>();
            foreach (var id in ids)
                payload.Add(FsIdNumber(id));
            return PanJson.Serialize(payload);
        }

        /// <summary>fs_id → 数字（fs_id 可能超过 long，JavaScriptSerializer 解析成 decimal/double）。</summary>
        private static object FsIdNumber(string raw)
        {
            long l;
            if (long.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out l))
                return l;
            decimal dec;
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out dec))
                return dec;
            return raw;
        }

        /// <summary>从异常里取 errno（取不到返回 int.MinValue 表示「不是业务错误」）。</summary>
        private static int ExErrno(QuarkApiException ex)
        {
            if (ex == null || ex.Code == null) return int.MinValue;
            try
            {
                return Convert.ToInt32(ex.Code, CultureInfo.InvariantCulture);
            }
            catch (Exception)
            {
                return int.MinValue;
            }
        }

        /// <summary>errno 非 0 就抛 <see cref="QuarkApiException"/>（带上 errno 与服务端原因）。</summary>
        private static void ThrowIfErrno(object res, string what)
        {
            // 根节点不是对象（例如服务端返回了数组或纯文本）时不能当成 errno=0 放过去 ——
            // 那会让上层以为「成功了」，然后在解析 list 时莫名其妙地拿到空结果。
            if (PanJson.AsDict(res) == null)
                throw new QuarkApiException(what + "失败：服务端返回的数据不是 JSON 对象。");

            int errno = PanJson.AsInt(PanJson.Get(res, "errno"));
            if (errno == BaiduConstants.ErrOk) return;

            string detail = PanJson.AsString(PanJson.Get(res, "errmsg"))
                            ?? PanJson.AsString(PanJson.Get(res, "error_msg"))
                            ?? PanJson.AsString(PanJson.Get(res, "error"))
                            ?? PanJson.AsString(PanJson.Get(res, "show_msg")) ?? "";
            string msg = what + "失败：" + BaiduConstants.DescribeErrno(errno);
            if (!string.IsNullOrEmpty(detail))
                msg = msg + "（" + detail + "）";
            throw new QuarkApiException(msg, errno, null);
        }

        // ---------------- 内部：HTTP ----------------

        /// <summary>
        /// 发一个请求并把响应解析成 JSON。
        /// <para>每个请求都带：Cookie、浏览器 UA、Referer、Origin。
        /// UA 用浏览器身份是因为取链走的是网页 API；下载直链的 UA 是另一套
        /// （<c>pan.baidu.com</c>），由上层下载器负责。</para>
        /// </summary>
        private async Task<object> SendAsync(HttpMethod method, string path,
            IDictionary<string, string> query, IDictionary<string, string> form,
            CancellationToken cancel)
        {
            string url = _apiBase + path;
            if (query != null && query.Count > 0)
                url = AppendQuery(url, query);

            using (var req = new HttpRequestMessage(method, url))
            {
                if (form != null && form.Count > 0)
                    req.Content = new FormUrlEncodedContent(form);

                PanClientProfile.Profile p = PanClientProfile.For(PanKind.Baidu);
                req.Headers.TryAddWithoutValidation("User-Agent", p.ApiUserAgent);
                req.Headers.TryAddWithoutValidation("Referer", p.Referer);
                req.Headers.TryAddWithoutValidation("Origin", p.Origin);
                req.Headers.TryAddWithoutValidation("Accept", "application/json, text/plain, */*");
                req.Headers.TryAddWithoutValidation("Accept-Encoding", "gzip, deflate");
                req.Headers.TryAddWithoutValidation("Accept-Language", "zh-CN,zh;q=0.9,en;q=0.8");
                req.Headers.TryAddWithoutValidation("Cache-Control", "no-cache");
                req.Headers.TryAddWithoutValidation("Pragma", "no-cache");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Dest", "empty");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Mode", "cors");
                req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-site");
                if (!string.IsNullOrEmpty(_cookieStr))
                    req.Headers.TryAddWithoutValidation("Cookie", _cookieStr);

                string text;
                int status;
                try
                {
                    using (var resp = await _http.SendAsync(req, cancel).ConfigureAwait(false))
                    {
                        status = (int)resp.StatusCode;
                        text = await ReadBodyAsync(resp).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (cancel.IsCancellationRequested)
                {
                    throw;
                }
                catch (OperationCanceledException)
                {
                    // 走到这里说明是 HttpClient 自己的超时（不是调用方取消）。
                    throw new QuarkApiException("百度接口请求超时（"
                        + BaiduConstants.TimeoutSeconds + "s）：" + path);
                }
                catch (Exception ex)
                {
                    // 把异常类型也带上：光一句「网络请求失败」在真机排障时毫无信息量。
                    throw new QuarkApiException("百度接口网络请求失败（" + ex.GetType().Name
                        + "）：" + (ex.Message ?? ""));
                }

                if (status < 200 || status >= 300)
                {
                    // 百度在「没认这串 Cookie」时经常回 **HTTP 400/403 + JSON 体里的 errno**。
                    // 直接把 HTTP 码甩出去毫无意义 —— 用户看到的是
                    // 「百度接口返回 HTTP 400："errmsg":"用户未登录","errno":-6…」，
                    // 既看不懂也不知道下一步该干什么。这里把 errno 翻成人话，
                    // 并针对最常见的原因（只复制了 BDUSS）给一句能照做的提示。
                    int errno = 0;
                    string errmsg = "";
                    try
                    {
                        object errObj = PanJson.Deserialize(text);
                        errno = PanJson.AsInt(PanJson.Get(errObj, "errno"));
                        errmsg = PanJson.AsString(PanJson.Get(errObj, "errmsg")) ?? "";
                    }
                    catch
                    {
                        // 体不是 JSON 就走下面的原文兜底
                    }

                    string detail = errno != 0
                        ? "errno=" + errno + (string.IsNullOrEmpty(errmsg) ? "" : "（" + errmsg + "）")
                                              + " —— " + BaiduConstants.DescribeErrno(errno)
                        : Truncate(text, 200);

                    string hint = "";
                    if (errno == BaiduConstants.ErrUnauthorized)
                        hint = "。百度没认这串 Cookie：光有 BDUSS 不够"
                             + "（会话还绑着 BAIDUID / BDCLND）。请用「内嵌登录」自动捕获整串，"
                             + "或在 F12 里复制**整串** Cookie。";

                    throw new QuarkApiException(
                        "百度接口返回 HTTP " + status + "：" + detail + hint,
                        errno != 0 ? (object)errno : null, null, status);
                }

                object obj = PanJson.Deserialize(text);
                if (obj == null)
                    throw new QuarkApiException("百度接口返回无法解析：" + Truncate(text, 200),
                        null, null, status);
                return obj;
            }
        }

        /// <summary>
        /// 读响应体，按 <c>Content-Encoding</c> **手动**解压。
        /// <para>
        /// 🚨 2026-12-01 真机修正：这里不能用 HttpClient 的自动解压。
        /// 百度的风控/WAF 拦截页会带 <c>Content-Encoding: gzip</c> 头，
        /// 但正文根本不是合法 gzip —— .NET 自动解压抛
        /// <see cref="InvalidDataException"/>（"解码时找到无效数据"），
        /// 把真正的 HTTP 403 状态码整个盖掉，用户看到的是一句看不懂的解码错误，
        /// 完全看不出"其实是被百度风控拦了"。
        /// </para>
        /// <para>
        /// 现在改成手动解压：<b>解不开就按原文用</b>，
        /// 这样状态码、errno、正文里的错误提示一个都不会丢。
        /// 同时也认 gzip 魔数 —— 有些网关会带 Content-Encoding 但正文没压缩。</para>
        /// </summary>
        private static async Task<string> ReadBodyAsync(HttpResponseMessage resp)
        {
            byte[] raw = await resp.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
            if (raw == null || raw.Length == 0) return "";

            string encoding = "";
            IEnumerable<string> encValues;
            if (resp.Content.Headers.TryGetValues("Content-Encoding", out encValues))
                encoding = string.Join(",", encValues ?? new string[0]).Trim().ToLowerInvariant();

            byte[] body = raw;
            if (encoding.Contains("gzip") || LooksGzip(raw))
            {
                byte[] unpacked;
                if (TryGunzip(raw, out unpacked)) body = unpacked;
            }
            else if (encoding.Contains("deflate"))
            {
                byte[] unpacked;
                if (TryInflate(raw, out unpacked)) body = unpacked;
            }

            return DecodeText(resp, body);
        }

        /// <summary>是不是 gzip 压缩数据（1F 8B 魔数）。</summary>
        private static bool LooksGzip(byte[] b)
        {
            return b != null && b.Length >= 2 && b[0] == 0x1F && b[1] == 0x8B;
        }

        /// <summary>尝试 gzip 解压；失败返回 false（正文原样返回，不抛）。</summary>
        private static bool TryGunzip(byte[] raw, out byte[] result)
        {
            result = null;
            try
            {
                using (var input = new MemoryStream(raw))
                using (var gz = new GZipStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    gz.CopyTo(output);
                    result = output.ToArray();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>尝试 deflate 解压；失败返回 false（正文原样返回，不抛）。</summary>
        private static bool TryInflate(byte[] raw, out byte[] result)
        {
            result = null;
            try
            {
                using (var input = new MemoryStream(raw))
                using (var df = new DeflateStream(input, CompressionMode.Decompress))
                using (var output = new MemoryStream())
                {
                    df.CopyTo(output);
                    result = output.ToArray();
                    return true;
                }
            }
            catch
            {
                return false;
            }
        }

        /// <summary>按响应声明的字符集解码正文（百度是 UTF-8，个别老接口是 GBK）。</summary>
        private static string DecodeText(HttpResponseMessage resp, byte[] bytes)
        {
            Encoding enc = Encoding.UTF8;
            var ct = resp == null ? null : resp.Content.Headers.ContentType;
            if (ct != null && !string.IsNullOrEmpty(ct.CharSet))
            {
                string cs = ct.CharSet.Trim().Trim('"').ToLowerInvariant();
                if (cs == "gbk" || cs == "gb2312" || cs == "gb18030" || cs == "gbk2312")
                {
                    try { enc = Encoding.GetEncoding(cs); }
                    catch { enc = Encoding.UTF8; }
                }
            }

            string text = enc.GetString(bytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            return text;
        }

        /// <summary>拼查询串（值要做 URL 编码，base64 的 sekey 里有 + / = 等字符）。</summary>
        private static string AppendQuery(string url, IDictionary<string, string> query)
        {
            var sb = new StringBuilder(url);
            char sep = url.IndexOf('?') >= 0 ? '&' : '?';
            foreach (var kv in query)
            {
                if (kv.Value == null) continue;
                sb.Append(sep);
                sb.Append(Uri.EscapeDataString(kv.Key));
                sb.Append('=');
                sb.Append(Uri.EscapeDataString(kv.Value));
                sep = '&';
            }
            return sb.ToString();
        }

        private static string Truncate(string s, int max)
        {
            if (string.IsNullOrEmpty(s)) return "";
            return s.Length <= max ? s : s.Substring(0, max) + "…";
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _http.Dispose(); } catch { }
            try { _handler.Dispose(); } catch { }
            try { _bdstokenGate.Dispose(); } catch { }
        }
    }
}
