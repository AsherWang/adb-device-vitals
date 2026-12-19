using System;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using AdbDeviceVitals.Services;

namespace AdbDeviceVitals
{
    /// <summary>
    /// 中国广电网上营业厅的「登录态」管理。设计口径来自 2026-11-15 的抓包调研：
    /// - 登录态不在 cookie，而在 sessionStorage（标签页级，关标签即丢）；
    /// - 业务请求要带页面 JS 现算的 Access 头和加密请求体，导出 cookie 重放无效；
    /// - 所以必须保留一个真实的浏览器标签页，不能自己发 HTTP。
    ///
    /// 本文件刻意放在项目根目录而不是 Services\：测试项目用通配符链接 Services\*.cs，没有 WebView2 引用。
    /// </summary>
    internal sealed class BroadnetSessionService : WebViewCarrierSessionService
    {
        internal const string LoginUrl = "https://www.10099.com.cn/login.html";
        private const string PersonalCenterUrl = "https://www.10099.com.cn/personal-center-number-order.html";

        // 登录判据：优先认 broadnetUserSessionId，辅以 broadnetUserPhoneInfo.isLogin，再兜底扫描键名。
        private const string DetectScript = @"(function(){
  var sid='', phone='', logged=false;
  var url = location.href;
  var onLoginPage = /login/i.test(url);
  try {
    sid = sessionStorage.getItem('broadnetUserSessionId') || '';
    var info = sessionStorage.getItem('broadnetUserPhoneInfo') || '';
    if (info) {
      try {
        var o = JSON.parse(info);
        if (o) {
          phone = String(o.phone || o.mobile || o.phoneNo || o.userPhone || '');
          var v = o.isLogin;
          if (v === true || v === 1 || v === '1' || v === 'true') logged = true;
          if (phone.length > 6) logged = true;
        }
      } catch(e) {
        if (/isLogin/i.test(info)) logged = true;
      }
    }
    if (sid.length > 8 && !onLoginPage) logged = true;
    if (!logged && !onLoginPage) {
      for (var i=0;i<sessionStorage.length;i++) {
        var k = sessionStorage.key(i) || '';
        var val = sessionStorage.getItem(k) || '';
        if (/^broadnet.*session.*id$/i.test(k) && val.length > 8) { logged=true; sid=val; break; }
      }
    }
  } catch(e) {}
  return JSON.stringify({logged: logged?1:0, phone: phone, sidLen: sid.length, url: url, onLoginPage: onLoginPage?1:0});
})()";

        // 跳过全国行政区划字典 broadnetRegionalList（~1.3 MB）及超大非会话键，将快照瘦身至 ~2 KB。
        private const string DumpScript = @"(function(){
  var o={};
  try {
    for (var i=0;i<sessionStorage.length;i++){
      var k=sessionStorage.key(i);
      if(!k || k==='broadnetRegionalList') continue;
      var v=sessionStorage.getItem(k) || '';
      if(v.length > 65536 && !/session|token|login|phone|user/i.test(k)) continue;
      o[k]=v;
    }
  } catch(e){}
  return JSON.stringify(o);
})()";

        // 个人中心页 DOM 兜底提取脚本（接口未抓到或 JSON 结构变动时使用）。
        private const string TrafficExtractScript = @"(function(){
  function t(el){ return el ? (el.innerText||'').trim() : ''; }
  var body = document.body ? (document.body.innerText||'') : '';
  var phone = (body.match(/1\d{2}\*{4}\d{4}/)||[])[0] || '';
  var balance = '', spend = '';
  var m1 = body.match(/话费余额\s*([\d.]+)\s*元/); if (m1) balance = m1[1];
  var m2 = body.match(/当月消费\s*([\d.]+)\s*元/); if (m2) spend = m2[1];
  var packages = [];
  var secs = document.querySelectorAll('.number-order-package-detail');
  for (var i=0;i<secs.length;i++) {
    if (t(secs[i].querySelector('.package-detail-title')).indexOf('套餐余量') < 0) continue;
    var lis = secs[i].querySelectorAll('.package-detail-list li');
    for (var j=0;j<lis.length;j++) {
      var li = lis[j];
      var name = t(li.querySelector('.package-sort-name-text'));
      var used = t(li.querySelector('.package-sort-used-num'));
      var nums = li.querySelectorAll('.package-sort-remain-text');
      var remain = nums.length ? t(nums[0]) : '';
      var total = nums.length > 1 ? t(nums[1]) : '';
      var rm = t(li.querySelector('.package-sort-remain-num'));
      var um = rm.match(/([A-Za-z]+)/);
      var unit = um ? um[1] : 'G';
      if (name) packages.push({name:name, used:used, remain:remain, total:total, unit:unit});
    }
  }
  return JSON.stringify({phone:phone, balance:balance, spend:spend, packages:packages});
})()";

        private bool _apiWarmed;

        internal BroadnetSessionService() : base("broadnet") { }

        protected override string DefaultPathPrefix => "broadnet";
        protected override string DirectoryErrorLabel => "广电";

        public override async Task<bool> EnsureLoggedInAsync()
        {
            if (IsLoggedIn) return true;
            if (string.IsNullOrEmpty(UserDataFolder))
            {
                SetStatus("广电目录不可用，无法打开登录页");
                return false;
            }

            try
            {
                WriteTrace("EnsureLoggedIn start");
                _apiWarmed = false;
                SawManualLoginPage = false;
                await PrepareManualWindowAsync();

                SetStatus("正在打开广电登录页…");
                WriteTrace("navigating " + LoginUrl);
                await Window.NavigateAndWaitAsync(LoginUrl);
                WriteTrace("navigation done");

                bool restored = await RestoreSnapshotAsync();
                WriteTrace("snapshot restored=" + restored);
                if (restored)
                {
                    SetStatus("已恢复上次的登录态，正在校验…");
                    // 恢复后直接导航「个人中心」页，避免登录页脚本冲掉刚注入的 sessionId。
                    Window.BeginApiCapture();
                    await Window.NavigateAndWaitAsync(PersonalCenterUrl);
                    WriteTrace("restored navigation to personal center done");
                    string checkRaw = await Window.EvaluateAsync(DetectScript);
                    Detection check = ParseDetection(checkRaw);
                    WriteTrace("restored check logged=" + (check.Logged ? "1" : "0")
                        + " onLoginPage=" + (check.OnLoginPage ? "1" : "0")
                        + " resCached=" + (Window.GetApiBody("qryUserRes") == null ? "0" : "1"));
                    if (check.Logged && !check.OnLoginPage) _apiWarmed = true;
                    if (!check.Logged || check.OnLoginPage)
                    {
                        SawManualLoginPage = check.OnLoginPage;
                        SetStatus("未能恢复登录，请在窗口中确认广电登录状态");
                    }
                }
                else
                {
                    SetStatus("请在窗口中登录 10099");
                }

                return await WaitForManualLoginAsync(requireVisibleWindow: false);
            }
            catch (Exception ex)
            {
                WriteTrace("ERROR " + ex);
                WriteErrorLog(ex);
                SetStatus("打开广电登录页失败：" + ex.GetType().Name + ": " + ex.Message
                    + "（详见 ~/adb-device-vitals/broadnet-error.log）");
                FinishWait(false, Status);
                return false;
            }
        }

        protected override async Task<BroadnetTraffic> RefreshCoreAsync()
        {
            try
            {
                WriteTrace("silent: begin, hasSnapshot=" + HasSnapshot + " logged=" + IsLoggedIn);
                await EnsureSilentWindowAsync();

                if (!IsLoggedIn || (RetrySnapshot && HasSnapshot))
                {
                    await Window.NavigateAndWaitAsync(LoginUrl);
                    bool restored = await RestoreSnapshotAsync();
                    WriteTrace("silent: snapshot restored=" + restored);
                    if (!restored) { WriteTrace("silent: snapshot restore failed"); return null; }
                }

                string freshUrl = PersonalCenterUrl + "?_t=" + DateTime.UtcNow.Ticks.ToString(CultureInfo.InvariantCulture);
                Window.BeginApiCapture();
                bool navigated = await Window.NavigateAndWaitAsync(freshUrl);
                for (int i = 0; i < 6 && Window.GetApiBody("qryBillInfo") == null; i++)
                    await Task.Delay(300);
                Detection check = ParseDetection(await Window.EvaluateAsync(DetectScript));
                WriteTrace("silent: check logged=" + (check.Logged ? "1" : "0")
                    + " onLoginPage=" + (check.OnLoginPage ? "1" : "0") + " navigated=" + (navigated ? "1" : "0"));
                if (!check.Logged || check.OnLoginPage)
                {
                    Window.EndApiCapture();
                    if (!navigated && !check.OnLoginPage)
                    {
                        WriteTrace("silent: navigation timed out before page load, keep snapshot for retry");
                        return null;
                    }
                    WriteTrace("silent: login unavailable");
                    return null;
                }

                if (!navigated && BroadnetTrafficParser.ParseApi(Window.GetApiBody("qryUserRes"), null)?.Packages.Count is not > 0)
                {
                    Window.EndApiCapture();
                    return null;
                }
                _apiWarmed = true;
                SetLoggedIn(check.Phone);
                await SaveSnapshotAsync();

                BroadnetTraffic traffic = await ReadTrafficAsync();
                WriteTrace("silent: result=" + (traffic == null ? "null" : traffic.Packages.Count + "pkgs"));
                return traffic;
            }
            catch (Exception ex)
            {
                WriteTrace("silent ERR " + ex);
                WriteErrorLog(ex);
                try { Window?.EndApiCapture(); } catch { }
                return null;
            }
            finally
            {
                HideSilentWindowIfNeeded();
            }
        }

        internal override async Task DetectOnceAsync(bool fromUserConfirm)
        {
            if (Window == null || Window.BrowserView.CoreWebView2 == null) return;
            try
            {
                string raw = await Window.EvaluateAsync(DetectScript);
                Detection detection = ParseDetection(raw);
                if (detection.Logged != LastLoggedForTrace || fromUserConfirm)
                {
                    LastLoggedForTrace = detection.Logged;
                    WriteTrace("detect logged=" + (detection.Logged ? "1" : "0")
                        + " raw=" + (raw == null ? "null" : raw));
                }
                if (!detection.Logged || detection.OnLoginPage)
                {
                    if (Waiting && detection.OnLoginPage) SawManualLoginPage = true;
                    if (fromUserConfirm) SetStatus("还没检测到登录态，请完成登录后重试");
                    return;
                }

                if (Waiting && SawManualLoginPage)
                {
                    History.Reauthenticated();
                    SawManualLoginPage = false;
                }
                await SaveSnapshotAsync();
                SetLoggedIn(detection.Phone);
                PollTimer.Stop();

                if (!_apiWarmed)
                {
                    _apiWarmed = true;
                    try
                    {
                        Window.BeginApiCapture();
                        await Window.NavigateAndWaitAsync(PersonalCenterUrl);
                        await Task.Delay(1200);
                        Window.EndApiCapture();
                        WriteTrace("api warmed: res=" + (Window.GetApiBody("qryUserRes") == null ? "null" : "ok"));
                    }
                    catch (Exception ex)
                    {
                        WriteTrace("api warm ERR " + ex.Message);
                        Window.EndApiCapture();
                    }
                }

                // 从用户视角「窗口关掉了」；实际是隐藏，保住标签页里的 sessionStorage。
                Window.Hide();
                FinishWait(true, Status);
            }
            catch (Exception ex)
            {
                if (fromUserConfirm) SetStatus("检测登录态失败：" + ex.Message);
            }
        }

        public override async Task<BroadnetTraffic> ReadTrafficAsync()
        {
            if (!IsLoggedIn || Window == null || Window.BrowserView.CoreWebView2 == null) return null;
            try
            {
                string resBody = Window.GetApiBody("qryUserRes");
                string billBody = Window.GetApiBody("qryBillInfo");
                WriteTrace("traffic: cached res=" + (resBody == null ? "null" : resBody.Length + "B")
                    + " bill=" + (billBody == null ? "null" : billBody.Length + "B"));
                if (resBody == null)
                {
                    WriteTrace("traffic: capture on, navigating");
                    Window.BeginApiCapture();
                    await Window.NavigateAndWaitAsync(PersonalCenterUrl);
                    for (int i = 0; i < 6; i++)
                    {
                        if (Window.GetApiBody("qryUserRes") != null) break;
                        await Task.Delay(400);
                    }
                    resBody = Window.GetApiBody("qryUserRes");
                    billBody = Window.GetApiBody("qryBillInfo");
                    Window.EndApiCapture();
                    WriteTrace("traffic: after nav res=" + (resBody == null ? "null" : resBody.Length + "B"));
                }

                BroadnetTraffic apiTraffic = BroadnetTrafficParser.ParseApi(resBody, billBody);
                if (apiTraffic != null && apiTraffic.Packages.Count > 0)
                {
                    WriteTrace("traffic via API: " + apiTraffic.Packages.Count + " packages, balance=" + apiTraffic.Balance
                        + ", used=" + apiTraffic.MonthlyUsed);
                    Window.EndApiCapture();
                    return apiTraffic;
                }
                WriteTrace("API path unavailable (res=" + (resBody == null ? "null" : "ok")
                    + ", bill=" + (billBody == null ? "null" : "ok") + "), fallback to DOM");

                Window.EndApiCapture();
                string raw = await Window.EvaluateAsync(TrafficExtractScript);
                BroadnetTraffic traffic = BroadnetTrafficParser.ParseDom(raw);
                WriteTrace(traffic == null ? "traffic DOM parse returned null"
                    : "traffic via DOM: " + traffic.Packages.Count + " packages, balance=" + traffic.Balance);
                return traffic;
            }
            catch (Exception ex)
            {
                WriteTrace("ReadTrafficAsync ERROR " + ex);
                try
                {
                    Window.EndApiCapture();
                    string raw = await Window.EvaluateAsync(TrafficExtractScript);
                    return BroadnetTrafficParser.ParseDom(raw);
                }
                catch
                {
                    return null;
                }
            }
        }

        private async Task<bool> RestoreSnapshotAsync()
        {
            if (string.IsNullOrEmpty(SnapshotPath) || !File.Exists(SnapshotPath)) return false;
            try
            {
                string json = ProtectedSnapshotStore.ReadText(SnapshotPath);
                if (string.IsNullOrEmpty(json)) return false;
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
                }
                string script = "(function(){var d=" + json + ";try{for(var k in d){sessionStorage.setItem(k,d[k]);}}catch(e){}return 1;})()";
                await Window.EvaluateAsync(script);
                return true;
            }
            catch
            {
                return false;
            }
        }

        private async Task SaveSnapshotAsync()
        {
            if (string.IsNullOrEmpty(SnapshotPath)) return;
            try
            {
                string raw = await Window.EvaluateAsync(DumpScript);
                if (string.IsNullOrWhiteSpace(raw)) return;
                string json = UnwrapJsonString(raw);
                if (json.Length == 0) return;
                ProtectedSnapshotStore.WriteText(SnapshotPath, json);
            }
            catch
            {
                // 快照只是免重复登录的优化，写失败不影响本次登录。
            }
        }

        private static Detection ParseDetection(string raw)
        {
            Detection result = new Detection();
            if (string.IsNullOrWhiteSpace(raw)) return result;
            try
            {
                string json = UnwrapJsonString(raw);
                using (JsonDocument doc = JsonDocument.Parse(json))
                {
                    JsonElement root = doc.RootElement;
                    if (root.TryGetProperty("logged", out JsonElement value)) result.Logged = value.GetInt32() != 0;
                    if (root.TryGetProperty("phone", out value)) result.Phone = value.GetString() ?? string.Empty;
                    if (root.TryGetProperty("onLoginPage", out value)) result.OnLoginPage = value.GetInt32() != 0;
                }
            }
            catch { }
            return result;
        }

        private sealed class Detection
        {
            internal bool Logged;
            internal bool OnLoginPage;
            public string Phone = string.Empty;
        }
    }
}
