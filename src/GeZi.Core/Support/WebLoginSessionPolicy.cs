// GeZi —— 多网盘下载器 (Multi-cloud downloader)
// Copyright (C) 2026  Yi Yuan
// 本文件经衍生分支（lanshaowei / 2026-12-01）修改：新增百度网盘支持及相关修复。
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
// along with this program.  If not, see <https://www.gnu.org/licenses/agpl-3.0/>.

using GeZi.Core.Api;

namespace GeZi.Core.Support
{
    /// <summary>
    /// 内嵌登录的**会话策略**：开登录窗口时，要不要先清掉浏览器里残留的旧会话。
    /// <para>
    /// 🚨 2026-12-01 新增。起因是用户报：
    /// 「登录过一次百度网盘，然后删除账户重新添加，打开浏览器后直接识别了缓存当中的那个账号，
    ///   无法添加其他账号」——
    /// 实测内嵌浏览器的资料目录（profile-baidu）里躺着 29 条百度 Cookie
    /// （BDUSS / BDUSS_BFESS / PTOKEN / UBI / STOKEN，横跨 .baidu.com /
    /// passport.baidu.com / pan.baidu.com / pcs.baidu.com 四个域），
    /// 删账号只删了软件里保存的档案，浏览器里的会话一点没动，
    /// 页面一打开服务端就认成登录态，直接把旧账号带出来。
    /// </para>
    /// <para>
    /// <b>为什么把这条规则提到 Core：</b>之前每家网盘各自在自己的入口里写
    /// <c>clearSessionOnStart: true/false</c> 字面量，
    /// 百度那家偏偏写成 <c>false</c>（当时为了"复用会话省得扫码"），
    /// 于是它成了唯一的例外，也成了唯一的坏掉的那家。
    /// 现在规则只有一处定义，界面层只能调用、不能各自决定。
    /// </para>
    /// </summary>
    public static class WebLoginSessionPolicy
    {
        /// <summary>
        /// 「登新账号 / 添加其他账号」时是否先清会话。
        /// <para>
        /// <b>恒为 true</b>，且**不按网盘区分**。
        /// 用户点「登录账号」「去登录新账号」时的意图就是"我要登进去"，
        /// 如果这时候浏览器里还留着上一次的会话，页面会直接跳进已登录首页，
        /// 用户连账号密码框都看不到 —— 于是既没法登新账号，也没法登回同一个号。
        /// </para>
        /// </summary>
        /// <param name="kind">网盘种类。保留参数是为了将来能按网盘细分策略，
        /// 也为了让调用方写起来是自解释的。</param>
        public static bool ClearOnStartForNewAccount(PanKind kind)
        {
            // ⚠️ 不要在这里按网盘开例外。
            //   2026-12-01 的百度就是因为"想复用会话省得扫码"而单独传了 false，
            //   结果用户永远登不进第二个账号（见类注释里的实测数据）。
            return true;
        }

        /// <summary>
        /// 「自动续期」时是否保留会话。
        /// <para>
        /// <b>恒为 false</b>。续期（目前只有阿里）靠的就是 profile 里那条老会话
        /// 把页面自己登好，再抓一次新令牌；清了这条机制 100% 失效。
        /// </para>
        /// </summary>
        public static bool KeepSessionForRenewal(PanKind kind)
        {
            return false;
        }
    }
}
