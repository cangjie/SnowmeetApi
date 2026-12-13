using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers.Order;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class QrCodeController : ControllerBase
    {
        private readonly IHttpContextAccessor _http;
        private IConfiguration _config;
        private readonly ApplicationDBContext _db;
        public QrCodeController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http)
        {
            _db = db;
            _config = config;
            _http = http;
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<ScanQrCode>>> StopQeryScan(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);

            ScanQrCode sq = await _db.scanQrCode.FindAsync(id);
            if (sq == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "未找到",
                    data = null
                });
            }
            if (sq.staff_id != staff.id)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "无权限",
                    data = null
                });
            }
            sq.stoped = 1;
            sq.update_date = DateTime.Now;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ScanQrCode>()
            {
                code = 0,
                message = "",
                data = sq
            });
        }
        [NonAction]
        public async Task<ScanQrCode> QueryScan(int id)
        {
            var contextOptions = new DbContextOptionsBuilder<ApplicationDBContext>()
                .UseSqlServer(Util.GetSqlServerConnectionString()).Options;
            var db = new ApplicationDBContext(contextOptions);
            List<ScanQrCode> sqList = await _db.scanQrCode.Where(s => s.id == id).AsNoTracking().ToListAsync();
            ScanQrCode? sq = sqList.Count == 0 ? null : sqList[0];
            for (int times = 0;
                times < 600 && DateTime.Now < sq.expire_time && sq.scaned == 0
                && sq.stoped == 0 && sq.authed == 0; times++)
            {
                System.Threading.Thread.Sleep(1000);
                try
                {
                    sqList = await db.scanQrCode.Where(s => s.id == id).AsNoTracking().ToListAsync();
                    sq = sqList.Count == 0 ? null : sqList[0];
                }
                catch (Exception err)
                {
                    Console.WriteLine(err.ToString());
                }
            }
            return sq;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<ScanQrCode>>> CreateNewScanQrCodeByStaff(string code, string scene,
            string purpose, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            scene = Util.UrlDecode(scene);
            purpose = Util.UrlDecode(purpose);
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            int lastId = 0;
            try
            {
                lastId = await _db.scanQrCode.MaxAsync(s => s.id);
            }
            catch
            {

            }
            lastId++;
            ScanQrCode qrCode = new ScanQrCode()
            {
                id = lastId,
                code = code + "_" + lastId.ToString(),
                platform = "wechat_oa",
                staff_id = staff.id,
                scene = scene,
                purpose = purpose,
                expire_time = DateTime.Now.AddSeconds(120)
            };
            await _db.scanQrCode.AddAsync(qrCode);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ScanQrCode>()
            {
                code = 0,
                message = "",
                data = qrCode
            });
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<ScanQrCode>>> QueryCell(int id, string cell,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            List<MemberSocialAccount> msaList = await _db.memberSocialAccount
                .Where(m => m.valid == 1 && m.type.Trim().Equals("cell") && m.num.Trim().Equals(cell.Trim()))
                .AsNoTracking().ToListAsync();
            if (msaList.Count <= 0)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "用户不存在",
                    data = null
                });
            }
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            ScanQrCode sq = await _db.scanQrCode.FindAsync(id);
            if (staff.title_level < 100)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "当前店员无权限",
                    data = null
                });
            }
            bool authed = await _cellAuthed(staff, cell, sq.platform, sq.scene, sq.purpose);
            sq.cell = cell.Trim();
            sq.authed = authed ? 1 : 0;
            sq.update_date = DateTime.Now;
            sq.scaner_member_id = msaList[0].member_id;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ScanQrCode>()
            {
                code = 0,
                message = "",
                data = sq
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<ScanQrCode>>>> GetTodayAuthCellList(
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            MemberController _mHelper = new MemberController(_db, _config);
            if (staff.title_level < 200)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            // 只列店员输手机号提交、还在等的（scaned=0、未作废）；顾客自己扫码验证的记录也带 cell，但不需要授权
            List<ScanQrCode> scanQrCodeList = await _db.scanQrCode
                .Where(s => s.cell != null && s.scaned == 0 && s.stoped == 0 && s.create_date >= DateTime.Now.Date)
                .OrderByDescending(s => s.create_date).AsNoTracking().ToListAsync();
            List<ScanQrCode.AuthCell> cellList = new List<ScanQrCode.AuthCell>();
            foreach (ScanQrCode sq in scanQrCodeList)
            {
                if (cellList.Any(c => c.cell.Trim().Equals(sq.cell.Trim())))
                {
                    continue;
                }
                bool authed = scanQrCodeList.Any(s => s.cell.Trim().Equals(sq.cell) && s.authed == 1);
                Member? member = await _mHelper.GetWholeMemberByNum(sq.cell.Trim(), "cell");
                ScanQrCode.AuthCell item = new ScanQrCode.AuthCell()
                {
                    id = sq.id,
                    cell = sq.cell,
                    authed = authed,
                    member = member,
                    submitTime = sq.create_date,
                    submitStaff = await _db.staff.FindAsync(sq.staff_id)
                };
                cellList.Add(item);
            }
            cellList = cellList.OrderBy(c => c.authed).ThenByDescending(c => c.submitTime).ToList();
            return Ok(new ApiResult<List<ScanQrCode.AuthCell>>()
            {
                code = 0,
                message = "",
                data = cellList
            });
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<ScanQrCode>>> GiveAuth(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff.title_level < 200)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            ScanQrCode sq = await _db.scanQrCode.FindAsync(id);
            sq.authed = 1;
            sq.auth_staff_id = staff.id;
            sq.update_date = DateTime.Now;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ScanQrCode>()
            {
                code = 0,
                message = "",
                data = sq
            });
        }
        [HttpGet("{scanId}")]
        public async Task<ActionResult<ApiResult<ScanQrCode>>> StartReceptWithoutScan(int scanId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            ScanQrCode code = await _db.scanQrCode.FindAsync(scanId);
            if (code == null)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "没查询到对象",
                    data = null
                });
            }
            code.stoped = 1;
            code.no_scan = 1;
            code.update_date = DateTime.Now;
            _db.scanQrCode.Entry(code).State = EntityState.Modified;
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "scan_qrcode",
                field_name = "no_scan",
                key_value = scanId,
                scene = "接待流程扫码",
                staff_id = staff.id,
                prev_value = "0",
                current_value = "1",
                is_manual = 1,
                manual_memo = ""
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ScanQrCode>()
            {
                code = 0,
                message = "",
                data = code
            });
        }

        // ====== 店铺接待扫码：顾客扫店员手机上的码，直接进小程序报到（不经公众号） ======
        // 判定规则见 Helpers/ReceptCheckinRules.cs；离开出码页作废码沿用 StopQeryScan。

        public class ReceptCheckinView
        {
            public int id { get; set; }
            public string code { get; set; } = "";
            public string qrText { get; set; } = "";
            public string stage { get; set; } = "";
            public DateTime? expireTime { get; set; }
            public int? memberId { get; set; }
            public string name { get; set; } = "";
            public string gender { get; set; } = "";
            public string cell { get; set; } = "";
            public string maskedCell { get; set; } = "";
            public int? paymentId { get; set; }
            public string couponWarning { get; set; } = "";
            // 只在顾客侧、且没有待支付的单时填：店员已经开好的单。stage 保持原值，旧版小程序忽略本字段
            public ReceptCheckinOrder? order { get; set; }
        }

        public class ReceptCheckinPhoneBody
        {
            public string code { get; set; } = "";
            public string encData { get; set; } = "";
            public string iv { get; set; } = "";
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> CreateReceptCheckinByStaff(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            ScanQrCode sq = await _newReceptRecord(staff.id);
            await _db.scanQrCode.AddAsync(sq);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = await _staffCheckinView(sq)
            });
        }

        // 店员在出码页输手机号进入：一次建好接待记录、写手机号、判授权，不用等出码页那张二维码生成好。
        // 授权规则同 QueryCell；记录建好后，店员页照旧用 GetReceptCheckinByStaff 轮询，店长在授权列表里授权。
        [HttpGet]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> EnterReceptByPhone(string cell, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            cell = (cell ?? "").Trim();
            List<MemberSocialAccount> msaList = await _db.memberSocialAccount
                .Where(m => m.valid == 1 && m.type.Trim().Equals("cell") && m.num.Trim().Equals(cell))
                .AsNoTracking().ToListAsync();
            if (msaList.Count <= 0)
            {
                return Ok(_checkinError("用户不存在"));
            }
            ScanQrCode sq = await _newReceptRecord(staff.id);
            sq.cell = cell;
            sq.scaner_member_id = msaList[0].member_id;
            sq.authed = await _cellAuthed(staff, cell, sq.platform, sq.scene, sq.purpose) ? 1 : 0;
            sq.update_date = DateTime.Now;
            await _db.scanQrCode.AddAsync(sq);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = await _staffCheckinView(sq)
            });
        }

        // 接待页「VIP开单」：店员在 VIP 列表里点一位 VIP 会员，不用顾客扫码、不用店长授权，直接进入开单，
        // 并视同身份已验证（2026-11-09 用户要求），其余开单流程照旧。
        // 做法：建一条已授权（authed = 1）的「手机号进入」接待记录，用途记成「VIP开单」。
        //   - 店员页拿到 stage = phone_authed，照旧进顾客信息页；
        //   - 开单保存时 ResolveReceptOrderVerified 认「同一店员、同一会员、当天已授权、未作废的手机号接待记录」，订单一生成 wechat_unverified 就是 1；
        //   - 用途单独记成「VIP开单」：_cellAuthed 的「当天同手机号已授权就放行」按用途匹配，
        //     所以这条记录不会让别的店员之后用普通手机号进入时免掉店长授权。
        // 只认有效、没被合并、当前是 VIP 的会员；会员没有登记手机号时拒绝（接待记录靠手机号标识身份，没有手机号就没法算已验证）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> EnterReceptByVip(int memberId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            Member? member = await _db.member.Where(m => m.id == memberId).AsNoTracking().FirstOrDefaultAsync();
            if (member == null || member.valid != 1 || member.merge_id != null)
            {
                return Ok(_checkinError("会员不存在"));
            }
            if (!member.is_vip)
            {
                return Ok(_checkinError("该会员不是VIP"));
            }
            List<string> cells = await _db.memberSocialAccount
                .Where(m => m.member_id == memberId && m.valid == 1 && m.type.Trim().Equals("cell"))
                .OrderBy(m => m.id).Select(m => m.num).AsNoTracking().ToListAsync();
            string? cell = cells.Select(c => (c ?? "").Trim()).FirstOrDefault(c => c != "");
            if (cell == null)
            {
                return Ok(_checkinError("该VIP会员没有登记手机号，请先在会员管理里补上手机号"));
            }
            ScanQrCode sq = await _newReceptRecord(staff.id);
            sq.purpose = "VIP开单";
            sq.cell = cell;
            sq.scaner_member_id = memberId;
            sq.authed = 1;
            sq.update_date = DateTime.Now;
            await _db.scanQrCode.AddAsync(sq);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = await _staffCheckinView(sq)
            });
        }

        // 新的店铺接待记录（还没保存）。scan_qrcode.id 不是自增列，沿用 CreateNewScanQrCodeByStaff 的 Max + 1
        private async Task<ScanQrCode> _newReceptRecord(int staffId)
        {
            int lastId = 0;
            try
            {
                lastId = await _db.scanQrCode.MaxAsync(s => s.id);
            }
            catch
            {

            }
            lastId++;
            return new ScanQrCode()
            {
                id = lastId,
                code = ReceptCheckinRules.BuildCode(ReceptCheckinRules.NewToken(), lastId),
                platform = "wechat_mini",
                staff_id = staffId,
                scene = "店铺接待",
                purpose = "顾客扫码进小程序",
                expire_time = DateTime.Now.AddSeconds(ReceptCheckinRules.QR_EXPIRE_SECONDS)
            };
        }

        // 手机号进入是否直接放行：店长及以上直接放行；普通店员要等店长授权，
        // 当天同一手机号（同平台、场景、用途）已经授权过的就直接放行
        private async Task<bool> _cellAuthed(Staff staff, string cell, string platform, string scene, string purpose)
        {
            if (staff.title_level >= 200)
            {
                return true;
            }
            return await _db.scanQrCode
                .Where(c => c.cell.Trim().Equals(cell.Trim()) && c.authed == 1 && c.create_date >= DateTime.Now.Date
                    && c.platform.Trim().Equals(platform.Trim()) && c.scene.Trim().Equals(scene.Trim()) && c.purpose.Trim().Equals(purpose.Trim()))
                .AnyAsync();
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> GetReceptCheckinByStaff(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(_checkinError("没有权限"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.id == id).AsNoTracking().FirstOrDefaultAsync();
            if (sq == null || !ReceptCheckinRules.IsCheckinCode(sq.code))
            {
                return Ok(_checkinError("未找到"));
            }
            if (sq.staff_id != staff.id)
            {
                return Ok(_checkinError("无权限"));
            }
            bool couponOk = !ReceptCheckinRules.IsVerified(sq) || await _ensureOldCustomerCoupon(sq.id);
            var view = await _staffCheckinView(sq);
            if (!couponOk) view.couponWarning = "老顾客券检查失败，请重新扫码重试";
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = view
            });
        }

        // 顾客扫码打开小程序后报到：记下扫码人；会员已有手机号的直接算验证通过
        [HttpGet]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> ScanReceptCheckin(string code, string sessionKey)
        {
            code = Util.UrlDecode(code ?? "").Trim();
            if (!ReceptCheckinRules.IsCheckinCode(code))
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            var (openId, unionId, sess) = await _loadWechatSession(sessionKey);
            if (sess == null)
            {
                return Ok(_checkinError("登录信息失效，请重新扫码"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.code == code).FirstOrDefaultAsync();
            if (sq == null)
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            DateTime now = DateTime.Now;
            string? reject = ReceptCheckinRules.CheckScanAllowed(sq, openId, now);
            if (reject != null)
            {
                return Ok(_checkinError(reject));
            }
            if (sq.scaned == 0)
            {
                sq.scaned = 1;
                sq.scan_time = now;
                sq.scaner_openid = openId;
                sq.scaner_unionid = unionId;
            }
            if (!ReceptCheckinRules.IsVerified(sq))
            {
                MemberController _memberHelper = new MemberController(_db, _config);
                Member? member = await _memberHelper.GetWholeMemberByNum(openId, MemberSocialAccount.TYPE_WECHAT_MINI_OPENID);
                if (member == null && sess.member_id != null)
                {
                    member = await _memberHelper.GetWholeMemberById((int)sess.member_id);
                }
                if (member != null)
                {
                    sq.scaner_member_id = member.id;
                    if (!string.IsNullOrWhiteSpace(member.cell))
                    {
                        sq.cell = member.cell.Trim();
                    }
                }
            }
            sq.update_date = now;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            bool couponOk = !ReceptCheckinRules.IsVerified(sq) || await _ensureOldCustomerCoupon(sq.id);
            var view = await _customerCheckinView(sq);
            if (!couponOk) view.couponWarning = "老顾客券检查失败，请告知店员";
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = view
            });
        }

        // 顾客用微信手机号一键授权验证身份：找到或建立会员（与支付前身份验证同一套规则）
        [HttpPost]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> VerifyReceptCheckinPhone(
            [FromBody] ReceptCheckinPhoneBody body, [FromQuery] string sessionKey)
        {
            string code = Util.UrlDecode(body?.code ?? "").Trim();
            var (openId, unionId, sess) = await _loadWechatSession(sessionKey);
            if (sess == null)
            {
                return Ok(_checkinError("登录信息失效，请重新扫码"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.code == code).FirstOrDefaultAsync();
            if (sq == null || sq.scaned == 0 || !ReceptCheckinRules.SameOpenId(sq.scaner_openid, openId))
            {
                return Ok(_checkinError("请重新扫描店员手机上的二维码"));
            }
            string phone;
            try
            {
                phone = WechatPhoneHelper.Decrypt(body.encData, body.iv, sess.session_key);
            }
            catch (Exception ex)
            {
                return Ok(_checkinError("手机号解析失败: " + ex.Message));
            }
            if (string.IsNullOrWhiteSpace(phone))
            {
                return Ok(_checkinError("手机号无效"));
            }
            var identityHelper = new PaymentIdentityController(_db, _config);
            int? memberId = await identityHelper.ResolveMemberByVerifiedPhone(phone, openId, "wechat", unionId, "店铺接待扫码");
            if (memberId == null)
            {
                return Ok(_checkinError("会员信息处理失败，请让店员按散客开单"));
            }
            if (sess.member_id != memberId)
            {
                sess.member_id = memberId;
                _db.miniSession.Entry(sess).State = EntityState.Modified;
            }
            sq.scaner_member_id = memberId;
            sq.cell = phone;
            sq.update_date = DateTime.Now;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            bool couponOk = await _ensureOldCustomerCoupon(sq.id);
            var view = await _customerCheckinView(sq);
            if (!couponOk) view.couponWarning = "老顾客券检查失败，请告知店员";
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = view
            });
        }

        // 顾客等待页轮询：店员选了微信支付就返回 paymentId，顾客手机直接跳去付款
        [HttpGet]
        public async Task<ActionResult<ApiResult<ReceptCheckinView>>> GetReceptCheckinByCustomer(string code, string sessionKey)
        {
            code = Util.UrlDecode(code ?? "").Trim();
            var (openId, _, sess) = await _loadWechatSession(sessionKey);
            if (sess == null)
            {
                return Ok(_checkinError("登录信息失效，请重新扫码"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.code == code).AsNoTracking().FirstOrDefaultAsync();
            if (sq == null || !ReceptCheckinRules.SameOpenId(sq.scaner_openid, openId))
            {
                return Ok(_checkinError("请重新扫描店员手机上的二维码"));
            }
            return Ok(new ApiResult<ReceptCheckinView>()
            {
                code = 0,
                message = "",
                data = await _customerCheckinView(sq)
            });
        }

        // 开单接口（租赁/养护草稿保存、零售下单）定 order.wechat_unverified 用，规则见 OrderVerifiedRules。
        // 不采信前端验证标记：匹配同一店员与会员的近期扫码，或当天已授权的手机号接待记录。
        // 返回 (库里原值, 新值, 担保的报到码 id)，新建订单原值按 0；没用到报到时 checkinId 为 null。
        [NonAction]
        public async Task<(bool prev, bool next, int? checkinId)> ResolveReceptOrderVerified(
            SnowmeetApi.Models.Order order, int staffId)
        {
            bool prev = false;
            int? savedMemberId = null;
            if (order.id != 0)
            {
                var saved = await _db.order.Where(o => o.id == order.id)
                    .Select(o => new { o.wechat_unverified, o.member_id }).AsNoTracking().FirstOrDefaultAsync();
                prev = saved != null && saved.wechat_unverified;
                savedMemberId = saved?.member_id;
                // 已经是 1 且会员没换，不用再查报到（草稿每改一次就保存一次）
                if (OrderVerifiedRules.ResolveOnSave(false, prev, savedMemberId, order.member_id))
                {
                    return (prev, true, null);
                }
            }
            ScanQrCode? checkin = null;
            if (order.member_id != null)
            {
                DateTime now = DateTime.Now;
                DateTime since = now.AddMinutes(-ReceptCheckinRules.CUSTOMER_WAIT_MINUTES);
                DateTime today = now.Date;
                int? memberId = order.member_id;
                List<ScanQrCode> candidates = await _db.scanQrCode
                    .Where(s => s.staff_id == staffId && s.scaner_member_id == memberId
                        && ((s.scaned == 1 && s.scan_time != null && s.scan_time > since)
                            || (s.scaned == 0 && s.authed == 1 && s.stoped == 0 && s.cell != null && s.create_date >= today)))
                    .AsNoTracking().ToListAsync();
                checkin = OrderVerifiedRules.PickVouchingCheckin(candidates, staffId, memberId, now);
            }
            bool next = OrderVerifiedRules.ResolveOnSave(checkin != null, prev, savedMemberId, order.member_id);
            return (prev, next, checkin?.id);
        }

        private async Task<(string? openId, string? unionId, MiniSession? session)> _loadWechatSession(string sessionKey)
        {
            var identityHelper = new PaymentIdentityController(_db, _config);
            var (openId, unionId, sess) = await identityHelper.LoadSessionContext(sessionKey);
            if (sess == null || (sess.session_type ?? "").Trim() != "wechat_mini_openid" || string.IsNullOrWhiteSpace(openId))
            {
                return (null, null, null);
            }
            return (openId.Trim(), unionId, sess);
        }

        private async Task<bool> _ensureOldCustomerCoupon(int checkinId)
        {
            try { await new ReceptOldCustomerCouponService(_db).EnsureAsync(checkinId); return true; }
            catch (Exception ex) { Console.Error.WriteLine("扫码接待优惠券检查失败: " + ex); return false; }
        }

        private async Task<ReceptCheckinView> _staffCheckinView(ScanQrCode sq)
        {
            ReceptCheckinView view = new ReceptCheckinView()
            {
                id = sq.id,
                code = sq.code,
                qrText = ReceptCheckinRules.BuildQrText(sq.code),
                stage = ReceptCheckinRules.StaffStage(sq, DateTime.Now),
                expireTime = sq.expire_time
            };
            // 扫码验证过的，或店员输手机号匹配到的会员（等授权时也带上，店员页显示是谁）
            if (sq.scaner_member_id != null && (view.stage == ReceptCheckinRules.STAFF_VERIFIED
                || view.stage == ReceptCheckinRules.STAFF_PHONE_AUTHED || view.stage == ReceptCheckinRules.STAFF_NEED_AUTH))
            {
                MemberController _memberHelper = new MemberController(_db, _config);
                Member? member = await _memberHelper.GetWholeMemberById((int)sq.scaner_member_id);
                view.memberId = sq.scaner_member_id;
                view.name = member == null ? "" : (member.real_name ?? "").Trim();
                view.gender = member == null ? "" : (member.gender ?? "").Trim();
                view.cell = (sq.cell ?? "").Trim();
                view.maskedCell = ReceptCheckinRules.MaskCell(sq.cell);
            }
            return view;
        }

        // 店员开好、不用顾客在手机上付款的单（招待等）。判定规则见 ReceptCheckinRules.PickDoneOrder
        private async Task<ReceptCheckinOrder?> _doneCheckinOrder(ScanQrCode sq)
        {
            if (!ReceptCheckinRules.IsVerified(sq) || sq.scan_time == null)
            {
                return null;
            }
            DateTime since = sq.scan_time.Value;
            int? memberId = sq.scaner_member_id;
            List<SnowmeetApi.Models.Order> candidates = await _db.order
                .Where(o => o.member_id == memberId && o.valid == 1 && o.dealed == 1 && o.biz_date >= since)
                .AsNoTracking().ToListAsync();
            SnowmeetApi.Models.Order? done = ReceptCheckinRules.PickDoneOrder(sq, candidates);
            if (done == null)
            {
                return null;
            }
            SnowmeetApi.Models.Order detail = await _db.order.Where(o => o.id == done.id)
                .Include(o => o.cares).Include(o => o.rentals).Include(o => o.retails).ThenInclude(r => r.product)
                .AsNoTracking().FirstAsync();
            return ReceptCheckinRules.BuildOrderView(detail);
        }

        private async Task<ReceptCheckinView> _customerCheckinView(ScanQrCode sq)
        {
            List<OrderPayment> payments = new List<OrderPayment>();
            if (ReceptCheckinRules.IsVerified(sq) && sq.scan_time != null)
            {
                DateTime since = sq.scan_time.Value;
                int? memberId = sq.scaner_member_id;
                payments = await _db.orderPayment.Include(p => p.order)
                    .Where(p => p.valid == 1 && p.status == "待支付" && p.create_date >= since
                        && p.order.valid == 1 && p.order.member_id == memberId)
                    .AsNoTracking().ToListAsync();
            }
            var (stage, paymentId) = ReceptCheckinRules.CustomerStage(sq, payments, DateTime.Now);
            return new ReceptCheckinView()
            {
                code = sq.code,
                stage = stage,
                maskedCell = ReceptCheckinRules.MaskCell(sq.cell),
                paymentId = paymentId,
                order = paymentId == null ? await _doneCheckinOrder(sq) : null
            };
        }

        // ====== 养护扫码取板：顾客扫店员手机上的码，直接进小程序验证本人（取代公众号 care_veri 码） ======
        // 判定规则见 Helpers/CarePickRules.cs；店员页验证通过后照旧自己完成「发板」任务

        public class CarePickView
        {
            public int id { get; set; }
            public int careId { get; set; }
            public string code { get; set; } = "";
            public string qrText { get; set; } = "";
            public string stage { get; set; } = "";
            public DateTime? expireTime { get; set; }
            // 扫码人不是下单会员时，告诉顾客应由哪个手机号的会员来扫
            public string orderMemberMaskedCell { get; set; } = "";
            public FoodVoucherSummary? foodVoucher { get; set; }
            public bool foodVoucherCheckPending { get; set; }
            public bool careFinished { get; set; }
            public bool isCancel { get; set; }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<CarePickView>>> CreateCarePickByStaff(int careId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            ApiResult<object?> r = await _staffHelper.CheckStaffLevel(100, sessionKey, sessionType);
            if (r != null)
            {
                return Ok(r);
            }
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            Care? care = await _db.care.Where(c => c.id == careId).AsNoTracking().FirstOrDefaultAsync();
            if (care == null || care.order_id == null)
            {
                return Ok(_checkinError("养护单不存在"));
            }
            // scan_qrcode.id 不是自增列，沿用 CreateNewScanQrCodeByStaff 的 Max + 1
            int lastId = 0;
            try
            {
                lastId = await _db.scanQrCode.MaxAsync(s => s.id);
            }
            catch
            {

            }
            lastId++;
            ScanQrCode sq = new ScanQrCode()
            {
                id = lastId,
                code = CarePickRules.BuildCode(ReceptCheckinRules.NewToken(), careId, lastId),
                platform = "wechat_mini",
                staff_id = staff.id,
                scene = "养护取板",
                purpose = "顾客扫码验证本人",
                expire_time = DateTime.Now.AddSeconds(CarePickRules.QR_EXPIRE_SECONDS)
            };
            await _db.scanQrCode.AddAsync(sq);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<CarePickView>()
            {
                code = 0,
                message = "",
                data = new CarePickView()
                {
                    id = sq.id,
                    careId = careId,
                    code = sq.code,
                    qrText = CarePickRules.BuildQrText(sq.code),
                    stage = CarePickRules.WAITING_SCAN,
                    expireTime = sq.expire_time
                }
            });
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<CarePickView>>> GetCarePickByStaff(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(_checkinError("没有权限"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.id == id).AsNoTracking().FirstOrDefaultAsync();
            if (sq == null || !CarePickRules.TryParseCareId(sq.code, out int careId))
            {
                return Ok(_checkinError("未找到"));
            }
            if (sq.staff_id != staff.id)
            {
                return Ok(_checkinError("无权限"));
            }
            int? orderMemberId = await _careOrderMemberId(careId);
            return Ok(new ApiResult<CarePickView>()
            {
                code = 0,
                message = "",
                data = new CarePickView()
                {
                    id = sq.id,
                    careId = careId,
                    code = sq.code,
                    stage = CarePickRules.StaffStage(sq, orderMemberId, DateTime.Now),
                    expireTime = sq.expire_time
                }
            });
        }

        // 顾客扫码打开小程序后验证：扫码人就是下单会员即通过。新微信号没有会员身份时返回 need_member，
        // 顾客页授权手机号绑定会员后再调一次（同一个人重复打开照常放行）
        [HttpGet]
        public async Task<ActionResult<ApiResult<CarePickView>>> VerifyCarePick(string code, string sessionKey)
        {
            code = Util.UrlDecode(code ?? "").Trim();
            if (!CarePickRules.TryParseCareId(code, out int careId))
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            var (openId, unionId, sess) = await _loadWechatSession(sessionKey);
            if (sess == null)
            {
                return Ok(_checkinError("登录信息失效，请重新扫码"));
            }
            ScanQrCode? sq = await _db.scanQrCode.Where(s => s.code == code).FirstOrDefaultAsync();
            if (sq == null)
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            DateTime now = DateTime.Now;
            string? reject = ReceptCheckinRules.CheckScanAllowed(sq, openId, now);
            if (reject != null)
            {
                return Ok(_checkinError(reject));
            }
            var identityHelper = new PaymentIdentityController(_db, _config);
            int? scannerMemberId = await identityHelper.ResolveScannerMemberId(sessionKey);
            if (sq.scaned == 0)
            {
                sq.scaned = 1;
                sq.scan_time = now;
                sq.scaner_openid = openId;
                sq.scaner_unionid = unionId;
            }
            sq.scaner_member_id = scannerMemberId;
            sq.update_date = now;
            _db.scanQrCode.Entry(sq).State = EntityState.Modified;
            await _db.SaveChangesAsync();

            int? orderMemberId = await _careOrderMemberId(careId);
            string stage = CarePickRules.ScannedStage(scannerMemberId, orderMemberId);
            string masked = "";
            if (stage == CarePickRules.MISMATCH && orderMemberId != null)
            {
                MemberController _memberHelper = new MemberController(_db, _config);
                Member? orderMember = await _memberHelper.GetWholeMemberById((int)orderMemberId);
                masked = ReceptCheckinRules.MaskCell(orderMember?.cell);
            }
            if (stage == CarePickRules.MATCHED)
            {
                var voucherState = await _buildCarePickFoodVoucherState(careId);
                return Ok(new ApiResult<CarePickView>()
                {
                    code = 0,
                    message = "",
                    data = new CarePickView()
                    {
                        id = sq.id,
                        careId = careId,
                        code = sq.code,
                        stage = stage,
                        orderMemberMaskedCell = masked,
                        foodVoucher = voucherState.foodVoucher,
                        foodVoucherCheckPending = voucherState.foodVoucherCheckPending,
                        careFinished = voucherState.careFinished,
                        isCancel = voucherState.isCancel
                    }
                });
            }
            return Ok(new ApiResult<CarePickView>()
            {
                code = 0,
                message = "",
                data = new CarePickView()
                {
                    id = sq.id,
                    careId = careId,
                    code = sq.code,
                    stage = stage,
                    orderMemberMaskedCell = masked
                }
            });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<CarePickView>>> GetCarePickFoodVoucher(string code, string sessionKey)
        {
            code = Util.UrlDecode(code ?? "").Trim();
            if (!CarePickRules.TryParseCareId(code, out int careId))
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            var (openId, _, sess) = await _loadWechatSession(sessionKey);
            if (sess == null)
            {
                return Ok(_checkinError("登录信息失效，请重新扫码"));
            }
            ScanQrCode? sq = await _db.scanQrCode.AsNoTracking().Where(s => s.code == code).FirstOrDefaultAsync();
            if (sq == null)
            {
                return Ok(_checkinError("二维码无效，请让店员换一个码"));
            }
            var identityHelper = new PaymentIdentityController(_db, _config);
            int? scannerMemberId = await identityHelper.ResolveScannerMemberId(sessionKey);
            int? orderMemberId = await _careOrderMemberId(careId);
            if ((sq.scaner_openid ?? "").Trim() != openId && !(orderMemberId != null && scannerMemberId == orderMemberId))
            {
                return Ok(_checkinError("没有权限"));
            }
            var voucherState = await _buildCarePickFoodVoucherState(careId);
            return Ok(new ApiResult<CarePickView>()
            {
                code = 0,
                message = "",
                data = new CarePickView()
                {
                    id = sq.id,
                    careId = careId,
                    code = sq.code,
                    stage = CarePickRules.MATCHED,
                    foodVoucher = voucherState.foodVoucher,
                    foodVoucherCheckPending = voucherState.foodVoucherCheckPending,
                    careFinished = voucherState.careFinished,
                    isCancel = voucherState.isCancel
                }
            });
        }

        private async Task<(FoodVoucherSummary? foodVoucher, bool foodVoucherCheckPending, bool careFinished, bool isCancel)>
            _buildCarePickFoodVoucherState(int careId)
        {
            var care = await _db.care.AsNoTracking()
                .Include(c => c.order)
                .Include(c => c.tasks.Where(t => t.valid == 1 && t.task_name == "发板"))
                .FirstOrDefaultAsync(c => c.id == careId);
            if (care == null)
            {
                return (null, false, false, false);
            }
            FoodVoucherSummary? voucher = null;
            if (care.order_id != null)
            {
                voucher = await new FoodVoucherService(_db, _config, _http).GetOrderFoodVoucherAsync(care.order_id.Value);
            }
            var finishTask = care.tasks?.FirstOrDefault(t => t.valid == 1 && t.task_name == "发板");
            bool careFinished = care.is_cancel || finishTask?.status == "已完成";
            // 餐券在支付后处理，取板本身不会发券；只在支付事件尚未处理完时显示等待。
            bool pending = !(voucher?.granted ?? false)
                && !care.is_cancel && care.valid == 1 && care.order_id != null
                && await _db.coreDataModLog.AsNoTracking().AnyAsync(log =>
                    log.table_name == "food_voucher_care_payment" && log.field_name == "ready" && log.key_value == care.order_id
                    && !_db.coreDataModLog.Any(done => done.table_name == "food_voucher_event"
                        && done.field_name == "care_paid" && done.key_value == log.id));
            return (voucher, pending, careFinished, care.is_cancel);
        }

        private async Task<int?> _careOrderMemberId(int careId)
        {
            return await _db.care.Where(c => c.id == careId).Select(c => c.order.member_id).FirstOrDefaultAsync();
        }

        private static ApiResult<object?> _checkinError(string message)
        {
            return new ApiResult<object?>()
            {
                code = 1,
                message = message,
                data = null
            };
        }

    }
}
