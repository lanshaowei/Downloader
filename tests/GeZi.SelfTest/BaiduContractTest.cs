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
using System.Text;
using GeZi.Core.Api;
using GeZi.Providers.Baidu;

namespace GeZi.SelfTest
{
    /// <summary>
    /// 百度网盘契约测试：验证「列分享根目录 → 列分享子目录 → 免转存取直链」
    /// 整条链路的**请求构造**与**响应解析**。
    /// <para>
    /// 不需要账号 —— 本地 mock 服务器扮演百度后端。
    /// </para>
    /// <para>
    /// 🚨 2026-12-01 真机对照后重写：百度把老的 <c>/share/init</c> 端点**用风控硬拦**了
    /// （浏览器同源 fetch 直接 "Failed to fetch"），现在分享页只调 <c>/share/list</c>。
    /// 而 <c>/share/list</c> 有<b>两种互斥</b>的请求形态，参数给错就会静默地
    /// 拿回根目录那份列表（用户看着像"进不去子目录"）：
    /// <list type="number">
    /// <item><description>根目录：<c>shorturl={22位码}</c> + <c>root=1</c>；</description></item>
    /// <item><description>子目录：<c>uk</c> + <c>shareid</c> + <c>dir={绝对路径}</c>，<b>不能带 root</b>。</description></item>
    /// </list>
    /// 这个测试就是专门把这两条钉死，免得以后改协议时又踩回去。
    /// </para>
    /// </summary>
    internal static class BaiduContractTest
    {
        /// <summary>测试用的 22 位短码（不含开头那个 1）。</summary>
        private const string ShortCode = "abcdefghijklmnopqrstuv";

        /// <summary>分享 id（真实响应里是数字，这里用脱敏后的假值）。</summary>
        private const string ShareId = "9000000000000001";

        /// <summary>分享者 uid（脱敏假值）。</summary>
        private const string Uk = "8000000000000001";

        /// <summary>根目录里的那个文件夹（脱敏假值）。</summary>
        private const string DirFsId = "7000000000000001";

        /// <summary>子目录里的那个文件（脱敏假值）。</summary>
        private const string FileFsId = "6000000000000001";

        /// <summary>不校验提取码的分享：整条链路走通 + 请求形态正确。</summary>
        internal static void Run()
        {
            RunWithoutPasscode();
            RunWithPasscode();
            RunConstants();
        }

        private static void RunWithoutPasscode()
        {
            var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";

                if (path.IndexOf("/api/gettemplatevariable", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"result\":{\"username\":\"testuser\",\"bdstoken\":\"TOKEN123\"}}");

                if (path.IndexOf("/share/list", StringComparison.Ordinal) >= 0)
                {
                    // 根目录形态：带 shorturl + root=1
                    if (path.IndexOf("shorturl=", StringComparison.Ordinal) >= 0)
                    {
                        return new MockHttpServer.MockResponse(
                            "{\"errno\":0,\"share_id\":" + ShareId + ",\"uk\":" + Uk
                            + ",\"title\":\"/示例目录\",\"cur_total\":1,\"list\":["
                            + "{\"fs_id\":\"" + DirFsId + "\",\"isdir\":\"1\","
                            + "\"path\":\"/示例目录\",\"server_filename\":\"示例目录\","
                            + "\"size\":\"0\",\"md5\":\"\"}]}");
                    }
                    // 子目录形态：uk + shareid + dir
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"share_id\":" + ShareId + ",\"uk\":" + Uk
                        + ",\"title\":\"/示例目录\",\"cur_total\":1,\"list\":["
                        + "{\"fs_id\":\"" + FileFsId + "\",\"isdir\":\"0\","
                        + "\"path\":\"/示例目录/sample.zip\",\"server_filename\":\"sample.zip\","
                        + "\"size\":\"1234567890\",\"md5\":\"md5zip\"}]}");
                }

                if (path.IndexOf("/share/tplconfig", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"data\":{\"sign\":\"SIGN-ABC\",\"timestamp\":1796085706}}");

                if (path.IndexOf("/api/sharedownload", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"list\":[{\"fs_id\":" + FileFsId + ","
                        + "\"path\":\"/示例目录/sample.zip\","
                        + "\"server_filename\":\"sample.zip\",\"size\":\"1234567890\","
                        + "\"md5\":\"md5zip\","
                        + "\"dlink\":\"https://d.pcs.baidu.com/file/x?sign=y\","
                        + "\"dlink_expires\":1796168406}]}");

                return new MockHttpServer.MockResponse("{\"errno\":404,\"show_msg\":\"unexpected path\"}");
            });

            using (server)
            using (var bd = new BaiduClient("BDUSS=fake; BAIDUID=fake", server.BaseUrl))
            {
                var shareRef = new PanShareRef
                {
                    Kind = PanKind.Baidu,
                    ShareId = ShortCode,
                    Passcode = "",
                };

                // ---- 根目录 ----
                var root = bd.ListShareAsync(shareRef, null).GetAwaiter().GetResult();
                Program.Check("baidu.root_count", root != null && root.Count == 1,
                    "count=" + (root == null ? -1 : root.Count));
                Program.Check("baidu.root_name",
                    root != null && root.Count == 1 && root[0].Name == "示例目录");
                Program.Check("baidu.root_isdir",
                    root != null && root.Count == 1 && root[0].IsDir);
                Program.Check("baidu.root_token_is_path",
                    root != null && root.Count == 1 && root[0].Token == "/示例目录",
                    "Token 必须是分享内的绝对路径（子目录定位靠它）");

                // ---- 子目录 ----
                var sub = bd.ListShareAsync(shareRef, DirFsId).GetAwaiter().GetResult();
                Program.Check("baidu.sub_count", sub != null && sub.Count == 1,
                    "count=" + (sub == null ? -1 : sub.Count));
                Program.Check("baidu.sub_name",
                    sub != null && sub.Count == 1 && sub[0].Name == "sample.zip");
                Program.Check("baidu.sub_size",
                    sub != null && sub.Count == 1 && sub[0].Size == 1234567890L,
                    "size=" + (sub != null && sub.Count == 1 ? sub[0].Size : -1));
                Program.Check("baidu.sub_notdir",
                    sub != null && sub.Count == 1 && !sub[0].IsDir);

                // ---- 取直链（免转存）----
                var links = bd.GetShareDownloadLinksAsync(shareRef, new List<PanFileEntry>(sub))
                    .GetAwaiter().GetResult();
                Program.Check("baidu.link_count", links != null && links.Count == 1,
                    "count=" + (links == null ? -1 : links.Count));
                Program.Check("baidu.link_dlink",
                    links != null && links.Count == 1
                    && links[0].DownloadUrl != null
                    && links[0].DownloadUrl.StartsWith("https://d.pcs.baidu.com/", StringComparison.Ordinal),
                    links != null && links.Count == 1 ? links[0].DownloadUrl : "");
                Program.Check("baidu.link_no_stored_id",
                    links != null && links.Count == 1 && string.IsNullOrEmpty(links[0].StoredId),
                    "免转存不应该产生转存副本 id");
            }

            // ---- 请求形态断言 ----
            var reqs = server.Requests;

            var listReqs = new List<MockHttpServer.RecordedRequest>();
            foreach (var r in reqs)
            {
                if ((r.Path ?? "").IndexOf("/share/list", StringComparison.Ordinal) >= 0)
                    listReqs.Add(r);
                // 🚨 老端点不能再被调用：它已被百度风控硬拦
                Program.Check("baidu.no_share_init",
                    (r.Path ?? "").IndexOf("/share/init", StringComparison.Ordinal) < 0,
                    "还调了 " + r.Path);
            }

            Program.Check("baidu.list_req_count", listReqs.Count >= 2,
                "count=" + listReqs.Count);

            // 根目录那一发：shorturl + root=1，且不能出现 dir / shareid / uk
            var rootReq = listReqs.Count > 0 ? listReqs[0] : null;
            string rootPath = rootReq == null ? "" : rootReq.Path;
            Program.Check("baidu.root_req_shorturl",
                rootPath.IndexOf("shorturl=" + ShortCode, StringComparison.Ordinal) >= 0,
                rootPath);
            Program.Check("baidu.root_req_has_root",
                rootPath.IndexOf("root=1", StringComparison.Ordinal) >= 0,
                rootPath);
            Program.Check("baidu.root_req_no_dir",
                rootPath.IndexOf("dir=", StringComparison.Ordinal) < 0,
                rootPath);
            Program.Check("baidu.root_req_no_shareid",
                rootPath.IndexOf("shareid=", StringComparison.Ordinal) < 0,
                rootPath);
            Program.Check("baidu.root_req_no_uk",
                rootPath.IndexOf("uk=", StringComparison.Ordinal) < 0,
                rootPath);
            Program.Check("baidu.root_req_no_sekey",
                rootPath.IndexOf("sekey=", StringComparison.Ordinal) < 0,
                "没有提取码的分享不该带 sekey");

            // 子目录那一发：uk + shareid + dir，且**不能**带 root
            var subReq = listReqs.Count > 1 ? listReqs[1] : null;
            string subPath = subReq == null ? "" : subReq.Path;
            Program.Check("baidu.sub_req_has_uk",
                subPath.IndexOf("uk=" + Uk, StringComparison.Ordinal) >= 0,
                subPath);
            Program.Check("baidu.sub_req_has_shareid",
                subPath.IndexOf("shareid=" + ShareId, StringComparison.Ordinal) >= 0,
                subPath);
            Program.Check("baidu.sub_req_has_dir",
                subPath.IndexOf("dir=", StringComparison.Ordinal) >= 0,
                subPath);
            Program.Check("baidu.sub_req_no_root",
                subPath.IndexOf("root=", StringComparison.Ordinal) < 0,
                "子目录请求带了 root 就只会退回根目录列表：" + subPath);
            Program.Check("baidu.sub_req_no_shorturl",
                subPath.IndexOf("shorturl=", StringComparison.Ordinal) < 0,
                subPath);

            // sharedownload：body 要有 fid_list / path_list；没有提取码时**不能**有 extra
            var dlReqs = new List<MockHttpServer.RecordedRequest>();
            foreach (var r in reqs)
                if ((r.Path ?? "").IndexOf("/api/sharedownload", StringComparison.Ordinal) >= 0)
                    dlReqs.Add(r);

            Program.Check("baidu.sharedownload_req_count", dlReqs.Count == 1,
                "count=" + dlReqs.Count);
            if (dlReqs.Count == 1)
            {
                string body = dlReqs[0].Body ?? "";
                Program.Check("baidu.sharedownload_has_fid_list",
                    body.IndexOf("fid_list=", StringComparison.Ordinal) >= 0, body);
                // 🚨 2026-12-01 真机定位：fid_list 必须是**纯数字数组** [123]，
                // 不是 [{"fs_id":123}] —— 发成对象数组服务端不认（errno 2），
                // 会被误判成"免转存不可用"，白白掉进转存兜底。
                Program.Check("baidu.sharedownload_fid_list_is_number_array",
                    body.IndexOf("fid_list=%5B" + FileFsId + "%5D", StringComparison.Ordinal) >= 0
                    || body.IndexOf("fid_list=[" + FileFsId + "]", StringComparison.Ordinal) >= 0,
                    body);
                Program.Check("baidu.sharedownload_fid_list_not_object",
                    body.IndexOf("fs_id", StringComparison.Ordinal) < 0,
                    body);
                Program.Check("baidu.sharedownload_has_path_list",
                    body.IndexOf("path_list=", StringComparison.Ordinal) >= 0, body);
                Program.Check("baidu.sharedownload_has_uk",
                    body.IndexOf("uk=" + Uk, StringComparison.Ordinal) >= 0, body);
                Program.Check("baidu.sharedownload_has_primaryid",
                    body.IndexOf("primaryid=" + ShareId, StringComparison.Ordinal) >= 0, body);
                Program.Check("baidu.sharedownload_no_extra",
                    body.IndexOf("extra=", StringComparison.Ordinal) < 0,
                    "没有提取码的分享不该带 extra.sekey：" + body);
                Program.Check("baidu.sharedownload_has_sign",
                    (dlReqs[0].Path ?? "").IndexOf("sign=SIGN-ABC", StringComparison.Ordinal) >= 0,
                    dlReqs[0].Path);
            }
        }

        /// <summary>有提取码的分享：先 /share/verify 换 sekey，之后请求都带上。</summary>
        private static void RunWithPasscode()
        {
            var server = new MockHttpServer(req =>
            {
                string path = req.Path ?? "";

                if (path.IndexOf("/api/gettemplatevariable", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"result\":{\"username\":\"u\",\"bdstoken\":\"TOKEN123\"}}");

                if (path.IndexOf("/share/verify", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse("{\"errno\":0,\"randsk\":\"RAND0\"}");

                if (path.IndexOf("/share/list", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"share_id\":" + ShareId + ",\"uk\":" + Uk
                        + ",\"title\":\"/x\",\"cur_total\":1,\"list\":["
                        + "{\"fs_id\":\"" + FileFsId + "\",\"isdir\":\"0\","
                        + "\"path\":\"/x/a.zip\",\"server_filename\":\"a.zip\","
                        + "\"size\":\"10\",\"md5\":\"m\"}]}");

                if (path.IndexOf("/share/tplconfig", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"data\":{\"sign\":\"SIGN-ABC\",\"timestamp\":1796085706}}");

                if (path.IndexOf("/api/sharedownload", StringComparison.Ordinal) >= 0)
                    return new MockHttpServer.MockResponse(
                        "{\"errno\":0,\"list\":[{\"fs_id\":" + FileFsId + ","
                        + "\"path\":\"/x/a.zip\",\"server_filename\":\"a.zip\",\"size\":\"10\","
                        + "\"dlink\":\"https://d.pcs.baidu.com/file/z?sign=q\"}]}");

                return new MockHttpServer.MockResponse("{\"errno\":404}");
            });

            using (server)
            using (var bd = new BaiduClient("BDUSS=fake", server.BaseUrl))
            {
                var shareRef = new PanShareRef
                {
                    Kind = PanKind.Baidu,
                    ShareId = ShortCode,
                    Passcode = "1234",
                };

                var files = bd.ListShareAsync(shareRef, null).GetAwaiter().GetResult();
                Program.Check("baidu.pwd_list_ok", files != null && files.Count == 1,
                    "count=" + (files == null ? -1 : files.Count));
                bd.GetShareDownloadLinksAsync(shareRef, new List<PanFileEntry>(files))
                    .GetAwaiter().GetResult();
            }

            var reqs = server.Requests;

            // /share/verify 必须被调用，且 body 里带提取码
            var verify = new List<MockHttpServer.RecordedRequest>();
            foreach (var r in reqs)
                if ((r.Path ?? "").IndexOf("/share/verify", StringComparison.Ordinal) >= 0)
                    verify.Add(r);

            Program.Check("baidu.verify_req_count", verify.Count == 1, "count=" + verify.Count);
            if (verify.Count == 1)
            {
                Program.Check("baidu.verify_has_pwd",
                    (verify[0].Body ?? "").IndexOf("pwd=1234", StringComparison.Ordinal) >= 0,
                    verify[0].Body);
                Program.Check("baidu.verify_surl_is_22",
                    (verify[0].Path ?? "").IndexOf("surl=" + ShortCode, StringComparison.Ordinal) >= 0,
                    verify[0].Path);
            }

            // verify 必须排在 share/list 前面（sekey 得先拿到）
            int verifyIdx = -1, listIdx = -1;
            for (int i = 0; i < reqs.Count; i++)
            {
                string p = reqs[i].Path ?? "";
                if (verifyIdx < 0 && p.IndexOf("/share/verify", StringComparison.Ordinal) >= 0) verifyIdx = i;
                if (listIdx < 0 && p.IndexOf("/share/list", StringComparison.Ordinal) >= 0) listIdx = i;
            }
            Program.Check("baidu.verify_before_list",
                verifyIdx >= 0 && listIdx >= 0 && verifyIdx < listIdx,
                "verify=" + verifyIdx + " list=" + listIdx);

            // 之后的 share/list 必须带 sekey（base64(randsk)）
            string expectedSeKey = Convert.ToBase64String(Encoding.UTF8.GetBytes("RAND0"));
            bool listHasSeKey = false;
            foreach (var r in reqs)
            {
                string p = r.Path ?? "";
                if (p.IndexOf("/share/list", StringComparison.Ordinal) >= 0
                    && p.IndexOf("sekey=", StringComparison.Ordinal) >= 0)
                {
                    listHasSeKey = true;
                    Program.Check("baidu.list_sekey_value",
                        p.IndexOf(Uri.EscapeDataString(expectedSeKey), StringComparison.Ordinal) >= 0
                        || p.IndexOf(expectedSeKey, StringComparison.Ordinal) >= 0,
                        p);
                }
            }
            Program.Check("baidu.list_has_sekey", listHasSeKey);

            // sharedownload 的 extra.sekey 也要带上
            bool dlHasExtra = false;
            foreach (var r in reqs)
            {
                if ((r.Path ?? "").IndexOf("/api/sharedownload", StringComparison.Ordinal) < 0) continue;
                string body = r.Body ?? "";
                if (body.IndexOf("extra=", StringComparison.Ordinal) >= 0
                    && body.IndexOf(expectedSeKey.Substring(0, 4), StringComparison.Ordinal) >= 0)
                {
                    dlHasExtra = true;
                }
            }
            Program.Check("baidu.sharedownload_has_extra", dlHasExtra);
        }

        /// <summary>端点常量与短码形态的硬约束。</summary>
        private static void RunConstants()
        {
            Program.Check("baidu.const_share_list",
                BaiduConstants.ShareListPath == "/share/list");
            Program.Check("baidu.const_share_verify",
                BaiduConstants.ShareVerifyPath == "/share/verify");
            Program.Check("baidu.const_no_share_init",
                !BaiduConstants.ShareListPath.Contains("init")
                && !BaiduConstants.ShareVerifyPath.Contains("init"),
                "老端点 /share/init 已被百度风控硬拦，不能再出现在常量表里");
            Program.Check("baidu.const_surl_22",
                BaiduConstants.SurlForVerify("abcdefghijklmnopqrstuv") == "abcdefghijklmnopqrstuv");
            Program.Check("baidu.const_surl_23",
                BaiduConstants.SurlForDownload("abcdefghijklmnopqrstuv") == "1abcdefghijklmnopqrstuv");
            Program.Check("baidu.const_normalize_strips_leading_1",
                BaiduConstants.NormalizeShortCode("1abcdefghijklmnopqrstuv") == "abcdefghijklmnopqrstuv");
            Program.Check("baidu.const_errno_cancelled",
                BaiduConstants.DescribeErrno(BaiduConstants.ErrShareCancelled).IndexOf("取消", StringComparison.Ordinal) >= 0);
            Program.Check("baidu.const_errno_bad_param",
                BaiduConstants.DescribeErrno(BaiduConstants.ErrBadParam).Length > 0);
        }
    }
}
