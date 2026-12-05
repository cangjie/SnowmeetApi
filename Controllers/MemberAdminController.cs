using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Users;
using SnowmeetApi.Services.Storage;
using SnowmeetApi.Services.Deposit;

namespace SnowmeetApi.Controllers
{
    // 会员管理（店员/店长侧）。鉴权：会员管理与会员明细相关接口 staff.title_level >= 100（所有店员，2026-10-30 起）；
    // 会员合并 >= 300；储值账户查询 >= 200。
    // 储值：生产只有「服务储值」一种（= C 类），depositType 入参留 A/B/C 接口、v1 仅 C 落地。
    // 系统标签 = 参与业务（派生，不入库）；自定义标签 = member_tag 表。
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class MemberAdminController : ControllerBase
    {
        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;
        private readonly IHttpContextAccessor _http;

        public MemberAdminController(ApplicationDBContext db, IConfiguration config, IHttpContextAccessor http)
        {
            _db = db;
            _config = config;
            _http = http;
        }

        // 业务标签集合（系统标签 = 会员参与过的业务类型）
        static readonly string[] BIZ_TAGS = { "租赁", "养护", "零售", "雪票", "二手回收", "水吧餐厅" };
        // 2026-10-30 用户要求：会员管理、会员明细页面对所有店员开放，不再限制权限（原先 200 = 店长及以上）。
        // 店员（100）及以上可用：搜索、会员明细、改资料、标签、手机号注册会员、储值充值、发次卡、发券。
        // 万龙对账（50）仍不可用。会员合并仍是系统管理员（ADMIN_LEVEL），储值账户查询两个页面仍是 MIN_LEVEL。
        const int STAFF_LEVEL = 100; // 所有店员
        const int MIN_LEVEL = 200; // 店长/管理员（储值账户查询页面）
        const int ADMIN_LEVEL = 300; // 系统管理员（会员合并等高危操作）

        private async Task<Staff?> GetStaff(string sessionKey, string sessionType)
        {
            return await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
        }

        private sealed record ProfileView(string? NickName, string? AvatarUrl);

        // 仅查询本页，避免逐个会员请求；画像列不可用时不能让会员管理整体不可用。
        private async Task<Dictionary<int, ProfileView>> GetProfilesAsync(List<int> ids)
        {
            if (ids.Count == 0) return new Dictionary<int, ProfileView>();
            try
            {
                var rows = await _db.memberProfile.AsNoTracking()
                    .Where(p => ids.Contains(p.member_id))
                    .Select(p => new { p.member_id, p.nick_name, p.avatar }).ToListAsync();
                string baseUrl = FileStorageOptions.From(_config).PublicBaseUrl;
                return rows.ToDictionary(p => p.member_id, p => new ProfileView(
                    string.IsNullOrWhiteSpace(p.nick_name) ? null : p.nick_name.Trim(),
                    string.IsNullOrWhiteSpace(p.avatar) ? null : UploadPaths.PublicUrl(baseUrl, p.avatar)));
            }
            catch (Exception ex)
            {
                Console.WriteLine("会员昵称头像读取失败：" + ex.Message);
                return new Dictionary<int, ProfileView>();
            }
        }

        // ───────────────────────── 1. 列表搜索（分页） ─────────────────────────
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> SearchMembersByStaff(string sessionKey,
            string? name = null, string? cell = null, string? gender = null, string? bizTypes = null,
            string? tags = null, int pageIndex = 1, int pageSize = 20, string sessionType = "wechat_mini_openid", bool? vip = null)
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });

            if (pageIndex < 1) pageIndex = 1;
            if (pageSize < 1 || pageSize > 100) pageSize = 20;

            // merge_id 非空 = 已被合并进其他会员的源会员，不出现在会员列表
            var q = _db.member.Where(m => m.valid == 1 && m.merge_id == null);
            // 只看 VIP：直接用 member.is_vip（索引 ix_member_is_vip），不关联标签表；vip 为空/false 不筛
            if (vip == true)
            {
                q = q.Where(m => m.is_vip);
            }
            if (!string.IsNullOrWhiteSpace(name))
            {
                string nm = name.Trim();
                q = q.Where(m => m.real_name.IndexOf(nm) >= 0);
            }
            if (!string.IsNullOrWhiteSpace(gender))
            {
                string g = gender.Trim();
                q = q.Where(m => m.gender == g);
            }
            if (!string.IsNullOrWhiteSpace(cell))
            {
                // 只按主手机号（type=cell）匹配；contact 是开单/合并时的联系方式快照，不代表会员本人，不参与搜索
                string cl = cell.Trim();
                q = q.Where(m => _db.memberSocialAccount.Any(a =>
                    a.member_id == m.id && a.valid == 1 && a.type == "cell" && a.num.Contains(cl)));
            }
            // 参与业务多选：需同时参与所选全部业务（AND，与自定义标签一致）
            List<string> bizList = string.IsNullOrWhiteSpace(bizTypes)
                ? new List<string>()
                : bizTypes.Split(',').Select(t => t.Trim()).Where(t => t != "").ToList();
            foreach (string btRaw in bizList)
            {
                string bt = btRaw;
                q = q.Where(m => _db.order.Any(o => o.member_id == m.id && o.valid == 1 && o.type == bt));
            }
            List<string> tagList = string.IsNullOrWhiteSpace(tags)
                ? new List<string>()
                : tags.Split(',').Select(t => t.Trim()).Where(t => t != "").ToList();
            foreach (string tgRaw in tagList)
            {
                string tg = tgRaw;
                q = q.Where(m => _db.memberTag.Any(x => x.member_id == m.id && x.valid && x.tag == tg));
            }

            int total = await q.CountAsync();
            List<Member> pageMembers = await q.OrderByDescending(m => m.id)
                .Skip((pageIndex - 1) * pageSize).Take(pageSize).AsNoTracking().ToListAsync();

            List<int> ids = pageMembers.Select(m => m.id).ToList();
            List<int?> idsN = ids.Select(i => (int?)i).ToList();

            // 只对当前页会员批量派生
            var cells = await _db.memberSocialAccount
                .Where(a => ids.Contains(a.member_id) && a.valid == 1 && a.type == "cell")
                .Select(a => new { a.member_id, a.num }).AsNoTracking().ToListAsync();
            var deposits = await _db.depositAccount
                .Where(a => ids.Contains(a.member_id) && a.valid == 1)
                .Select(a => new { a.member_id, a.income_amount, a.consume_amount }).AsNoTracking().ToListAsync();
            var pts = await _db.point
                .Where(p => ids.Contains(p.member_id) && p.valid == 1)
                .Select(p => new { p.member_id, p.points }).AsNoTracking().ToListAsync();
            var ctags = await _db.memberTag
                .Where(t => ids.Contains(t.member_id) && t.valid)
                .Select(t => new { t.member_id, t.tag }).AsNoTracking().ToListAsync();
            var bizRows = await _db.order
                .Where(o => idsN.Contains(o.member_id) && o.valid == 1 && BIZ_TAGS.Contains(o.type))
                .Select(o => new { o.member_id, o.type }).Distinct().AsNoTracking().ToListAsync();
            var profiles = await GetProfilesAsync(ids);

            var items = pageMembers.Select(m =>
            {
                profiles.TryGetValue(m.id, out var profile);
                return new
                {
                    id = m.id,
                    name = m.real_name,
                    nickName = profile?.NickName,
                    avatarUrl = profile?.AvatarUrl,
                    gender = m.gender,
                    isVip = m.is_vip,
                    phone = cells.Where(c => c.member_id == m.id).Select(c => c.num).FirstOrDefault() ?? "",
                    deposit = Math.Round(deposits.Where(d => d.member_id == m.id).Sum(d => d.income_amount - d.consume_amount), 2),
                    points = pts.Where(p => p.member_id == m.id).Sum(p => p.points),
                    sys = bizRows.Where(b => b.member_id == m.id).Select(b => b.type).ToList(),
                    custom = ctags.Where(t => t.member_id == m.id).Select(t => t.tag).ToList()
                };
            }).ToList();

            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { items, total } });
        }

        // ───────────────────────── 2. 会员详情 ─────────────────────────
        [HttpGet("{memberId}")]
        public async Task<ActionResult<ApiResult<object>>> GetMemberDetailByStaff(int memberId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });

            Member m = await _db.member.Where(x => x.id == memberId).AsNoTracking().FirstOrDefaultAsync();
            if (m == null)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });

            var profiles = await GetProfilesAsync(new List<int> { memberId });
            profiles.TryGetValue(memberId, out var profile);

            var msaAll = await _db.memberSocialAccount
                .Where(a => a.member_id == memberId && a.valid == 1)
                .Select(a => new { a.type, a.num }).AsNoTracking().ToListAsync();
            string cell = msaAll.Where(a => a.type == "cell").Select(a => a.num).FirstOrDefault() ?? "";

            var depAccts = await _db.depositAccount
                .Where(a => a.member_id == memberId && a.valid == 1)
                .Select(a => new { a.type, a.income_amount, a.consume_amount }).AsNoTracking().ToListAsync();
            double depositTotal = Math.Round(depAccts.Sum(a => a.income_amount - a.consume_amount), 2);
            // 按 type 分组（预留 A/B/C；目前仅「服务储值」= C）
            var depositByType = depAccts.GroupBy(a => a.type)
                .Select(g => new { type = g.Key, available = Math.Round(g.Sum(a => a.income_amount - a.consume_amount), 2) }).ToList();

            int points = await _db.point.Where(p => p.member_id == memberId && p.valid == 1).SumAsync(p => (int?)p.points) ?? 0;

            List<string> sysTags = await _db.order
                .Where(o => o.member_id == memberId && o.valid == 1 && BIZ_TAGS.Contains(o.type))
                .Select(o => o.type).Distinct().AsNoTracking().ToListAsync();
            List<string> customTags = await _db.memberTag
                .Where(t => t.member_id == memberId && t.valid).Select(t => t.tag).AsNoTracking().ToListAsync();

            // 绑定账户（只读展示）；contactCells = 合并会员时保留的联系手机号
            var accounts = new
            {
                wechatOpenId = msaAll.Where(a => a.type == "wechat_mini_openid").Select(a => a.num).FirstOrDefault(),
                wechatUnionId = msaAll.Where(a => a.type == "wechat_unionid").Select(a => a.num).FirstOrDefault(),
                alipayPayerId = msaAll.Where(a => a.type == "alipay_payerid").Select(a => a.num).FirstOrDefault(),
                cell = cell,
                contactCells = msaAll.Where(a => a.type == "contact").Select(a => a.num).ToList()
            };

            // 最近订单（轻量直查，避免 GetCommonOrders 重 include）：每单带订单金额 / 减免 / 实付和用了哪些券、卡（2026-11-14）
            var recentOrders = await new SnowmeetApi.Services.MemberRecentOrderService(_db).GetAsync(memberId, 30);

            // 名下次卡（已退款的卡一并列出，带 is_refund 供前端标灰——不能让它凭空消失，
            // 店员查会员时需要能看到"这张卡退过款"）
            var punchCards = await _db.punchCard
                .Where(c => c.member_id == memberId)
                .Select(c => new { c.id, c.biz_type, c.card_name, c.total, c.punches, c.is_refund })
                .AsNoTracking().ToListAsync();

            int equipmentCount = await _db.memberEquipment
                .Where(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null)
                .CountAsync();

            var data = new
            {
                id = m.id,
                name = m.real_name,
                nickName = profile?.NickName,
                avatarUrl = profile?.AvatarUrl,
                gender = m.gender,
                isVip = m.is_vip,
                phone = cell,
                source = m.source,
                following_wechat = m.following_wechat,
                depositTotal = depositTotal,
                depositByType = depositByType,
                points = points,
                sys = sysTags,
                custom = customTags,
                accounts = accounts,
                recentOrders = recentOrders,
                punchCards = punchCards,
                equipmentCount = equipmentCount
            };
            return Ok(new ApiResult<object>() { code = 0, message = "", data = data });
        }

        // ───────────────────────── 2b. 修改会员资料（姓名/性别/手机号，全程留 core_data_mod_log）─────────────────────────
        public class UpdateProfileRequest
        {
            public int memberId { get; set; }
            public string? realName { get; set; }
            public string? gender { get; set; }
            public string? cell { get; set; }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> UpdateMemberProfile([FromBody] UpdateProfileRequest req,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (req == null)
                return Ok(new ApiResult<object>() { code = 1, message = "参数为空", data = null });

            MemberController memberHelper = new MemberController(_db, _config);
            Member ori = await memberHelper.GetWholeMemberById(req.memberId);
            if (ori == null)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });

            // 1) 手机号改绑（先做；被他人占用则整单不改）—— 复用 Unbind/Bind，两者各写 core_data_mod_log
            string newCell = (req.cell ?? "").Trim();
            string curCell = (ori.cell ?? "").Trim();
            if (newCell != "" && newCell != curCell)
            {
                bool takenByOther = await _db.memberSocialAccount.AnyAsync(m =>
                    m.valid == 1 && m.type == "cell" && m.num == newCell && m.member_id != req.memberId);
                if (takenByOther)
                    return Ok(new ApiResult<object>() { code = 1, message = "手机号已被他人绑定", data = null });
                if (curCell != "")
                    await memberHelper.UnbindMemberMainCellNum(req.memberId, curCell, "会员详情修改手机号", staff);
                MemberSocialAccount msa = await memberHelper.BindMemberMainCellNum(req.memberId, newCell, "会员详情修改手机号", staff);
                if (msa == null)
                    return Ok(new ApiResult<object>() { code = 1, message = "手机号绑定失败", data = null });
            }

            // 2) 姓名/性别（复用 UpdateMemberInfo 内置的 real_name/gender 差异日志）
            Member m = new Member()
            {
                id = req.memberId,
                real_name = req.realName != null ? req.realName.Trim() : (ori.real_name ?? ""),
                gender = req.gender != null ? req.gender.Trim() : (ori.gender ?? ""),
                currentContactNum = null,
                memberSocialAccounts = new List<MemberSocialAccount>()
            };
            await memberHelper.UpdateMemberInfo(m, staff, "会员详情修改资料");

            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { id = req.memberId } });
        }

        // ───────────────────────── 2b. 设置 / 取消 VIP ─────────────────────────
        // VIP 是 member.is_vip 字段（带索引），不是标签——会员列表「只看 VIP」要快。所有店员（≥100）可设，和标签维护一致。
        // 状态没变就什么都不写（不记日志）；改了就记一条 core_data_mod_log（谁、什么时候、0→1 / 1→0）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> SetMemberVip(int memberId, bool vip,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            Member? m = await _db.member.AsTracking().FirstOrDefaultAsync(x => x.id == memberId);
            if (m == null || m.valid != 1)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });
            if (m.merge_id != null)
                return Ok(new ApiResult<object>() { code = 1, message = "该会员已被合并，请到合并后的会员上设置", data = null });
            if (m.is_vip != vip)
            {
                m.is_vip = vip;
                m.update_date = DateTime.Now;
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("member", "is_vip", memberId, "会员详情页设置VIP",
                    null, staff.id, vip ? "0" : "1", vip ? "1" : "0", vip ? "设为VIP" : "取消VIP"));
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { isVip = m.is_vip } });
        }

        // ───────────────────────── 3. 标签维护 ─────────────────────────
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> AddMemberTag(int memberId, string tag,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            tag = (tag ?? "").Trim();
            if (tag == "")
                return Ok(new ApiResult<object>() { code = 1, message = "标签为空", data = null });
            bool exists = await _db.memberTag.AnyAsync(t => t.member_id == memberId && t.valid && t.tag == tag);
            if (!exists)
            {
                MemberTag mt = new MemberTag()
                {
                    id = 0,
                    member_id = memberId,
                    tag = tag,
                    staff_id = staff.id,
                    valid = true,
                    create_date = DateTime.Now
                };
                await _db.memberTag.AddAsync(mt);
                await _db.SaveChangesAsync();
            }
            List<string> customTags = await _db.memberTag
                .Where(t => t.member_id == memberId && t.valid).Select(t => t.tag).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { custom = customTags } });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> RemoveMemberTag(int memberId, string tag,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            tag = (tag ?? "").Trim();
            List<MemberTag> rows = await _db.memberTag
                .Where(t => t.member_id == memberId && t.valid && t.tag == tag).ToListAsync();
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].valid = false;
                _db.memberTag.Entry(rows[i]).State = EntityState.Modified;
            }
            if (rows.Count > 0) await _db.SaveChangesAsync();
            List<string> customTags = await _db.memberTag
                .Where(t => t.member_id == memberId && t.valid).Select(t => t.tag).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { custom = customTags } });
        }

        // 标签库（可后台维护的预设标签字典）
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetTagLibrary(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            var tags = await _db.memberTagPreset
                .Where(t => t.valid)
                .OrderBy(t => t.sort).ThenBy(t => t.id)
                .Select(t => new { tag = t.tag, group = t.group_name }).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { tags } });
        }

        // ───────────────────────── 3b. 标签库维护（合并/删除/新增，只管 member_tag_preset）─────────────────────────
        // 库标签 + 每个被多少会员使用（用量>0 不允许删除，只能先合并）
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetTagLibraryWithStats(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            var presets = await _db.memberTagPreset.Where(t => t.valid)
                .OrderBy(t => t.sort).ThenBy(t => t.id)
                .Select(t => new { t.tag, t.group_name }).AsNoTracking().ToListAsync();
            // 每个 tag 被多少会员使用（member_tag valid，去重 member_id）
            var usage = await _db.memberTag.Where(t => t.valid)
                .GroupBy(t => t.tag)
                .Select(g => new { tag = g.Key, cnt = g.Select(x => x.member_id).Distinct().Count() })
                .AsNoTracking().ToListAsync();
            var tags = presets.Select(p => new
            {
                tag = p.tag,
                group = p.group_name,
                count = usage.Where(u => u.tag == p.tag).Select(u => u.cnt).FirstOrDefault()
            }).ToList();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { tags } });
        }

        // 合并：把标签 from 迁到 to —— 会员身上的 from 改成 to（已有 to 则去重），from 从标签库移除
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> MergeTagPreset(string from, string to,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            from = (from ?? "").Trim();
            to = (to ?? "").Trim();
            if (from == "" || to == "" || from == to)
                return Ok(new ApiResult<object>() { code = 1, message = "合并参数无效", data = null });

            // 已经拥有 to 的会员集合（valid）
            var haveTo = await _db.memberTag.Where(t => t.valid && t.tag == to)
                .Select(t => t.member_id).Distinct().ToListAsync();
            // 会员身上所有 valid 的 from 标签行
            List<MemberTag> fromRows = await _db.memberTag.Where(t => t.valid && t.tag == from).ToListAsync();
            var seen = new HashSet<int>(haveTo);
            for (int i = 0; i < fromRows.Count; i++)
            {
                MemberTag r = fromRows[i];
                if (seen.Contains(r.member_id))
                {
                    r.valid = false;           // 该会员已有 to，去重掉 from
                }
                else
                {
                    r.tag = to;                // 迁移到 to
                    seen.Add(r.member_id);
                }
                _db.memberTag.Entry(r).State = EntityState.Modified;
            }
            // from 从标签库移除；确保 to 在库里（不在则加）
            List<MemberTagPreset> fromPresets = await _db.memberTagPreset.Where(p => p.valid && p.tag == from).ToListAsync();
            for (int i = 0; i < fromPresets.Count; i++)
            {
                fromPresets[i].valid = false;
                _db.memberTagPreset.Entry(fromPresets[i]).State = EntityState.Modified;
            }
            bool toExists = await _db.memberTagPreset.AnyAsync(p => p.valid && p.tag == to);
            if (!toExists)
            {
                await _db.memberTagPreset.AddAsync(new MemberTagPreset() { id = 0, tag = to, sort = 0, valid = true, create_date = DateTime.Now });
            }
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { moved = fromRows.Count } });
        }

        // 删除库标签：仅当没有会员在用（member_tag valid 用量=0）才允许
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> DeleteTagPreset(string tag,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            tag = (tag ?? "").Trim();
            if (tag == "")
                return Ok(new ApiResult<object>() { code = 1, message = "标签为空", data = null });
            int used = await _db.memberTag.Where(t => t.valid && t.tag == tag).Select(t => t.member_id).Distinct().CountAsync();
            if (used > 0)
                return Ok(new ApiResult<object>() { code = 1, message = "已被 " + used + " 个会员使用，不能删除（请先合并）", data = null });
            List<MemberTagPreset> rows = await _db.memberTagPreset.Where(p => p.valid && p.tag == tag).ToListAsync();
            for (int i = 0; i < rows.Count; i++)
            {
                rows[i].valid = false;
                _db.memberTagPreset.Entry(rows[i]).State = EntityState.Modified;
            }
            if (rows.Count > 0) await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { deleted = rows.Count } });
        }

        // 新增库标签
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> AddTagPreset(string tag, string sessionKey,
            string? groupName = null, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            tag = (tag ?? "").Trim();
            if (tag == "")
                return Ok(new ApiResult<object>() { code = 1, message = "标签为空", data = null });
            bool exists = await _db.memberTagPreset.AnyAsync(p => p.valid && p.tag == tag);
            if (!exists)
            {
                await _db.memberTagPreset.AddAsync(new MemberTagPreset()
                {
                    id = 0, tag = tag, group_name = string.IsNullOrWhiteSpace(groupName) ? null : groupName.Trim(),
                    sort = 999, valid = true, create_date = DateTime.Now
                });
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { tag } });
        }

        // ───────────────────────── 4. 手机号注册会员 ─────────────────────────
        public class RegisterRequest
        {
            public string cell { get; set; }
            public string? realName { get; set; }
            public string? gender { get; set; }
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> RegisterMemberByPhone([FromBody] RegisterRequest req,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            string cell = (req?.cell ?? "").Trim();
            if (cell.Length < 6)
                return Ok(new ApiResult<object>() { code = 1, message = "手机号无效", data = null });

            MemberController memberHelper = new MemberController(_db, _config);
            Member existing = await memberHelper.GetWholeMemberByNum(cell, "cell");
            if (existing != null)
            {
                return Ok(new ApiResult<object>()
                {
                    code = 0,
                    message = "",
                    data = new { exists = true, id = existing.id, name = existing.real_name, gender = existing.gender, phone = cell }
                });
            }

            Member member = new Member()
            {
                id = 0,
                real_name = (req.realName ?? "").Trim(),
                gender = (req.gender ?? "").Trim(),
                source = "店员注册",
                valid = 1,
                following_wechat = 0
            };
            await _db.member.AddAsync(member);
            await _db.SaveChangesAsync();

            MemberSocialAccount msa = await memberHelper.BindMemberMainCellNum(member.id, cell, "店员注册", staff);
            if (msa == null)
                return Ok(new ApiResult<object>() { code = 1, message = "手机号已被其它会员占用", data = null });

            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { exists = false, id = member.id, name = member.real_name, gender = member.gender, phone = cell }
            });
        }

        // ───────────────────────── 5. 充值储值（depositType 留 A/B/C 接口，v1 仅 C=服务储值） ─────────────────────────
        public class ChargeRequest
        {
            public int memberId { get; set; }
            public string depositType { get; set; } = "C";
            public double amount { get; set; }
            public string? chargeType { get; set; }   // 充值类型：储值送装备/二手回收/零售赠送/预定/其他赠送 → deposit_balance.biz_type
            public string? mi7Code { get; set; }      // 七色米订单号 → deposit_balance.biz_id
            public string? memo { get; set; }         // 备注 → deposit_balance.memo
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> ChargeMemberDeposit([FromBody] ChargeRequest req,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (req == null || req.amount <= 0)
                return Ok(new ApiResult<object>() { code = 1, message = "金额无效", data = null });
            if (string.IsNullOrWhiteSpace(req.chargeType))
                return Ok(new ApiResult<object>() { code = 1, message = "请选择充值类型", data = null });
            bool memberExists = await _db.member.AnyAsync(m => m.id == req.memberId && m.valid == 1);
            if (!memberExists)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });

            // v1：A/B/C 三类暂只有 C（= 服务储值）。depositType 已入参，未来扩展 type/sub_type 映射。
            DepositController depositHelper = new DepositController(_db, _config);
            await depositHelper.DepositCharge(req.memberId, 0, Math.Round(req.amount, 2),
                DateTime.Now.AddYears(50), sessionKey, sessionType,
                "服务储值", "", (req.mi7Code ?? "").Trim(), req.chargeType.Trim(), (req.memo ?? "").Trim());

            double depositTotal = await _db.depositAccount
                .Where(a => a.member_id == req.memberId && a.valid == 1)
                .SumAsync(a => (double?)(a.income_amount - a.consume_amount)) ?? 0;
            return Ok(new ApiResult<object>()
            {
                code = 0, message = "", data = new { depositTotal = Math.Round(depositTotal, 2) }
            });
        }

        // ───────────────────────── 6. 发放次卡/季卡（卡种来自商品目录） ─────────────────────────
        public class PunchCardRequest
        {
            public int memberId { get; set; }
            // 卡种只传商品 id：业务类型/卡名/次数一律服务端从 product + category 现取，
            // 不接受前端传字符串（前端传名称的话，改个字就能发出一张目录里根本没有的卡）
            public int productId { get; set; }
        }

        // 卡类商品的权威识别方式：product.category_code 命中 category 表中
        // biz_type ∈ {租赁, 养护} 且 name ∈ {次卡, 季卡} 的那几行（与 RentController 同一套口径）
        [NonAction]
        private async Task<List<Category>> GetCardCategories()
        {
            return await _db.category
                .Where(c => c.valid == 1 && (c.name == "次卡" || c.name == "季卡")
                    && (c.biz_type == "租赁" || c.biz_type == "养护"))
                .AsNoTracking().ToListAsync();
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardPresets(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            // 卡种来自「次卡/季卡商品维护」那批商品，不再从 punch_card 表 DISTINCT 已发出去的卡——
            // 那样会把历史遗留叫法一并列出来（同一种卡既有"单项10次卡"又有"养护单项10次卡"），
            // 而且新建的卡种在发出第一张之前根本不会出现在列表里。
            List<Category> cardCats = await GetCardCategories();
            List<string> codes = cardCats.Where(c => !string.IsNullOrEmpty(c.code)).Select(c => c.code).ToList();
            if (codes.Count == 0)
            {
                return Ok(new ApiResult<object>() { code = 0, message = "", data = new { presets = new List<object>() } });
            }
            List<Product> products = await _db.product
                .Where(p => p.valid == 1 && p.category_code != null && codes.Contains(p.category_code))
                .AsNoTracking().ToListAsync();
            var presets = products.Select(p =>
            {
                Category cat = cardCats.Where(c => c.code == p.category_code).FirstOrDefault();
                bool isSeason = cat != null && cat.name == "季卡";
                return new
                {
                    productId = p.id,
                    // 字段名沿用 biz_type / card_name / total，前端按业务类型过滤的既有逻辑不用改
                    biz_type = cat == null ? "" : cat.biz_type,
                    card_type = cat == null ? "" : cat.name,
                    card_name = p.name,
                    total = isSeason ? null : p.punch_total,   // 季卡不限次数
                    isSeason = isSeason,
                    careProjectCount = p.care_project_count,   // 养护次卡：1=单项 / 2=双项
                    // 下架的卡种仍可发放（可能是不对外售卖的赠品卡），但要让店员看得出来
                    onShelves = p.on_shelves == 1
                };
            })
            // 次卡没配次数就发不出卡，不列出来
            .Where(x => x.isSeason || x.total != null)
            .OrderBy(x => x.biz_type).ThenBy(x => x.card_type).ThenBy(x => x.card_name).ToList();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { presets } });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> GrantPunchCard([FromBody] PunchCardRequest req,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (req == null || req.productId <= 0)
                return Ok(new ApiResult<object>() { code = 1, message = "参数无效", data = null });
            bool memberExists = await _db.member.AnyAsync(m => m.id == req.memberId && m.valid == 1);
            if (!memberExists)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });
            Product p = await _db.product.Where(x => x.id == req.productId && x.valid == 1)
                .AsNoTracking().FirstOrDefaultAsync();
            List<Category> cardCats = await GetCardCategories();
            Category cat = (p == null || string.IsNullOrEmpty(p.category_code)) ? null
                : cardCats.Where(c => c.code == p.category_code).FirstOrDefault();
            if (cat == null)
                return Ok(new ApiResult<object>() { code = 1, message = "卡种不存在", data = null });
            bool isSeason = cat.name == "季卡";
            if (!isSeason && (p.punch_total == null || p.punch_total <= 0))
                return Ok(new ApiResult<object>() { code = 1, message = "该卡种未配置次数", data = null });

            PunchCard card = new PunchCard()
            {
                id = 0,
                biz_type = cat.biz_type,
                card_name = p.name,
                member_id = req.memberId,
                total = isSeason ? null : p.punch_total,   // 季卡 total=null 即"不限次数"
                punches = 0,
                // 养护次卡的单项/双项跟着卡走：核销时按它推默认服务项，不再只靠卡名里有没有「双项」
                care_project_count = p.care_project_count,
                create_date = DateTime.Now
            };
            await _db.punchCard.AddAsync(card);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { id = card.id } });
        }

        // ───────────────────────── 7. 发券（券模板，直绑该会员） ─────────────────────────
        public class CouponRequest
        {
            public int memberId { get; set; }
            public int templateId { get; set; }
            public int count { get; set; } = 1;
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetCouponTemplates(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            // TicketTemplate 模型只映射了 id/type/name/memo/hide/expire_date 子集（biz_type/currency_value 在 DB 有列、模型未映射，v1 不取）
            var templates = await _db.ticketTemplate
                .Where(t => t.hide == 0)
                .Select(t => new { id = t.id, name = t.name, type = t.type, memo = t.memo })
                .AsNoTracking().ToListAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { templates } });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> GrantCoupon([FromBody] CouponRequest req,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < STAFF_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (req == null || req.count <= 0 || req.count > 50)
                return Ok(new ApiResult<object>() { code = 1, message = "数量无效", data = null });
            Member member = await _db.member.Where(m => m.id == req.memberId && m.valid == 1)
                .Include(m => m.memberSocialAccounts.Where(a => a.valid == 1)).AsNoTracking().FirstOrDefaultAsync();
            if (member == null)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });
            TicketTemplate tpl = await _db.ticketTemplate.FindAsync(req.templateId);
            if (tpl == null)
                return Ok(new ApiResult<object>() { code = 1, message = "券模板不存在", data = null });

            string openId = member.wechatMiniOpenId ?? "";
            DateTime now = DateTime.Now;
            // 有效期与其它发券路径共用同一份口径：固定截止日 > 启用后 N 天 > 永久。
            // 原来这里是「模板有 expire_date 就抄，否则写死 30 天」，完全不看 available_days——
            // 模板 16 老顾客券配的是 2000 天，从后台发出去却只有 30 天。
            DateTime expire = TicketTemplateRules.ResolveTicketExpireDate(tpl, now);

            int granted = 0;
            for (int i = 0; i < req.count; i++)
            {
                string code = Util.GetRandomCode(9);
                int retry = 0;
                while (await _db.card.AnyAsync(c => c.card_no == code) && retry < 1000)
                {
                    code = Util.GetRandomCode(9);
                    retry++;
                }
                if (retry >= 1000) continue;
                Card card = new Card() { card_no = code, is_ticket = 1, type = "" };
                await _db.card.AddAsync(card);
                await _db.SaveChangesAsync();

                Ticket ticket = new Ticket()
                {
                    code = code,
                    template_id = tpl.id,
                    name = (tpl.name ?? "").Trim(),
                    memo = (tpl.memo ?? "").Trim(),
                    member_id = req.memberId,
                    open_id = openId,
                    start_date = now,
                    expire_date = expire,
                    used = 0,
                    is_active = 1,
                    valid = 1,
                    shared = 0,
                    printed = 0,
                    // 会员详情页发券 = 员工发券三条途径里的第一条（另两条：分享小程序卡片、
                    // 扫固定二维码，尚未落地）。channel 标明来源、staff_id 记下经手人，
                    // 后台「优惠券管理」的发券人显示与筛选只认 staff_id 这一列。
                    channel = "系统后台",
                    staff_id = staff.id,
                    miniapp_recept_path = (tpl.miniapp_recept_path ?? "").Trim(),
                    create_date = now
                };
                await _db.ticket.AddAsync(ticket);
                await _db.SaveChangesAsync();
                granted++;
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { granted } });
        }

        // ───────────────────────── 8. 会员合并（当前会员 → 目标会员） ─────────────────────────
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> MergeMemberByStaff(int sourceMemberId, int targetMemberId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < ADMIN_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (sourceMemberId == targetMemberId)
                return Ok(new ApiResult<object>() { code = 1, message = "不能合并到自己", data = null });
            Member source = await _db.member.AsNoTracking().FirstOrDefaultAsync(m => m.id == sourceMemberId);
            Member target = await _db.member.AsNoTracking().FirstOrDefaultAsync(m => m.id == targetMemberId);
            if (source == null || target == null)
                return Ok(new ApiResult<object>() { code = 1, message = "会员不存在", data = null });
            if (source.is_merge == 1)
                return Ok(new ApiResult<object>() { code = 1, message = "该会员已被合并过", data = null });
            if (target.is_merge == 1)
                return Ok(new ApiResult<object>() { code = 1, message = "目标会员已被合并，不能作为合并目标", data = null });

            MemberController memberHelper = new MemberController(_db, _config);
            string? coachBlock = await memberHelper.MergeBlockReasonAsync(sourceMemberId, targetMemberId);
            if (coachBlock != null)
                return Ok(new ApiResult<object>() { code = 1, message = coachBlock, data = null });
            await memberHelper.MergeMember(sourceMemberId, targetMemberId);
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { sourceMemberId, targetMemberId } });
        }

        // ───────────────────────── 9. 会员资产速览（开单页会员条用；店员级 100 可读，仅返回聚合数） ─────────────────────────
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMemberAssetsByStaff(int memberId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });

            double depositTotal = await _db.depositAccount
                .Where(a => a.member_id == memberId && a.valid == 1)
                .SumAsync(a => (double?)(a.income_amount - a.consume_amount)) ?? 0;
            int points = await _db.point.Where(p => p.member_id == memberId && p.valid == 1)
                .SumAsync(p => (int?)p.points) ?? 0;
            // 已退款的卡（is_refund）钱已退回顾客，不算会员资产
            var cards = await _db.punchCard.Where(c => c.member_id == memberId && !c.is_refund && !c.refund_pending)
                .Select(c => new { c.total, c.punches, c.biz_type }).AsNoTracking().ToListAsync();
            // 次卡剩余聚合：季卡（total=NULL 不限次数）不计入
            int punchRemaining = cards.Where(c => c.total != null).Sum(c => (c.total ?? 0) - (c.punches ?? 0));
            // 按业务线拆开：开单页会员条要按当前业务显示，否则养护开单看到「次卡 20 次」
            // （其实是租赁次卡）会让店员以为这单能用卡
            int rentPunchRemaining = cards.Where(c => c.total != null && c.biz_type == "租赁")
                .Sum(c => (c.total ?? 0) - (c.punches ?? 0));
            int carePunchRemaining = cards.Where(c => c.total != null && c.biz_type == "养护")
                .Sum(c => (c.total ?? 0) - (c.punches ?? 0));
            // 季卡（total=NULL 即不限次数）单独计张数——它不占次数，但顾客确实"有卡"，
            // 原来只统计次卡剩余次数，导致只有季卡的会员在会员条上什么都不显示
            int rentSeasonCount = cards.Count(c => c.total == null && c.biz_type == "租赁");
            int careSeasonCount = cards.Count(c => c.total == null && c.biz_type == "养护");
            // 可用优惠券：与开单选券弹层 GetMemberTicketsByStaff 同口径（valid + is_active + 未使用 + 未过期）
            DateTime today = DateTime.Now.Date;
            int ticketCount = await _db.ticket.Where(t => t.member_id == memberId
                && t.valid == 1 && t.is_active == 1 && t.used == 0
                && (t.expire_date == null || t.expire_date >= today)).CountAsync();

            return Ok(new ApiResult<object>()
            {
                code = 0, message = "",
                data = new
                {
                    depositTotal = Math.Round(depositTotal, 2), points, punchRemaining,
                    ticketCount,
                    rentPunchRemaining, carePunchRemaining,
                    rentSeasonCount, careSeasonCount
                }
            });
        }

        // ───────────────────────── 9b. 开单页会员卡列表（次卡/季卡等各类卡，含上次使用时间） ─────────────────────────
        // bizType 传「养护」/「租赁」按业务线过滤（养护开单不显示租赁卡），不传返回全部
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMemberCardsByStaff(int memberId,
            string? bizType, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });

            // 已退款的卡（is_refund）不出现在开单选卡列表里——钱已退回顾客，不能再用来抵扣
            var q = _db.punchCard.Where(c => c.member_id == memberId && !c.is_refund && !c.refund_pending);
            if (!string.IsNullOrWhiteSpace(bizType))
                q = q.Where(c => c.biz_type == bizType.Trim());
            var cards = await q
                .OrderByDescending(c => c.id)
                .Select(c => new { c.id, c.biz_type, c.card_name, c.total, c.punches,
                    c.equip_type, c.equip_brand, c.equip_brand_id, c.equip_scale, c.equip_serial,
                    c.care_project_count })   // 1=单项 / 2=双项，历史卡为 NULL；开单页自动选卡据此先选双项
                .AsNoTracking().ToListAsync();
            // 只取部分字段的查询不会按编号填名字；只存了编号的季卡库里品牌文字是空的，换完名字再判断绑没绑装备
            var brands = await SnowmeetApi.Services.BrandCatalog.LoadAsync(_db);
            List<int> cardIds = cards.Select(c => c.id).ToList();
            var lastUsed = await _db.punchCardUsed
                .Where(u => cardIds.Contains(u.card_id) && u.valid)
                .GroupBy(u => u.card_id)
                .Select(g => new { card_id = g.Key, lastUsedDate = g.Max(u => u.create_date) })
                .AsNoTracking().ToListAsync();
            var data = cards.Select(c => new
            {
                c.id,
                c.biz_type,
                c.card_name,
                c.total,
                punches = c.punches ?? 0,
                remaining = c.total == null ? (int?)null : c.total - (c.punches ?? 0),
                isSeason = c.total == null,   // total=NULL 即季卡（不限次数）
                c.equip_type,
                equip_brand = brands.Display(c.equip_brand_id, c.equip_brand),
                c.equip_brand_id,
                c.equip_scale,
                c.equip_serial,
                // 限装备季卡：三个展示字段全非空即绑定（serial 暂不参与限制，未来启用序列号校验再加）
                equipBound = SnowmeetApi.Helpers.CareCardRules.RequiresEquipmentBinding(c.total, c.card_name)
                    && !string.IsNullOrWhiteSpace(c.equip_type)
                    && !string.IsNullOrWhiteSpace(brands.Display(c.equip_brand_id, c.equip_brand))
                    && !string.IsNullOrWhiteSpace(c.equip_scale),
                lastUsedDate = lastUsed.Where(l => l.card_id == c.id)
                    .Select(l => (DateTime?)l.lastUsedDate).FirstOrDefault(),
                // 季卡「每天限用一次」：季卡不限总次数，没有这道闸就等于无限次免费。
                // 今天已核销过的季卡在开单选卡列表里禁选（服务端 PlaceCareOrder 也会再拦一道）。
                // 次卡靠剩余次数天然受限，不受此规则约束。
                usedToday = c.total == null && lastUsed.Any(l => l.card_id == c.id
                    && l.lastUsedDate.Date == DateTime.Now.Date)
            }).ToList();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = data });
        }

        // ───────────────────────── 10. 储值账户管理（列表 + 详情） ─────────────────────────
        // 以有效流水修正单个会员的有效储值账户，写操作仅系统管理员可执行。
        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> RecalculateMemberDepositByStaff(int memberId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < ADMIN_LEVEL)
                return Ok(new ApiResult<object> { code = 1, message = "没有权限", data = null });
            if (memberId <= 0 || !await _db.member.AnyAsync(m => m.id == memberId && m.valid == 1))
                return Ok(new ApiResult<object> { code = 1, message = "会员不存在", data = null });
            int changed = await new DepositSummaryService(_db).RecalculateMemberAsync(memberId, "手动储值流水汇总", staff.id);
            return Ok(new ApiResult<object> { code = 0, message = "", data = new { memberId, changedAccounts = changed } });
        }

        // 列表：按手机号搜会员，按会员分组返回名下储值账户（总储值/已消费/可用）
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> SearchDepositAccountsByStaff(string? cell,
            int pageIndex = 1, int pageSize = 20, string sessionKey = "", string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < MIN_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            if (pageIndex < 1) pageIndex = 1;
            if (pageSize < 1 || pageSize > 100) pageSize = 20;

            var q = _db.depositAccount.Where(a => a.valid == 1);
            if (!string.IsNullOrWhiteSpace(cell))
            {
                // 只按主手机号（type=cell）匹配；contact 联系手机号不参与搜索（与会员搜索同一原则）
                string cl = cell.Trim();
                q = q.Where(a => _db.memberSocialAccount.Any(m =>
                    m.member_id == a.member_id && m.valid == 1 && m.type == "cell" && m.num.Contains(cl)));
            }

            // 按会员分组分页（最新开户的会员排前）
            var memberGroups = q.GroupBy(a => a.member_id)
                .Select(g => new { memberId = g.Key, maxAccountId = g.Max(a => a.id) });
            int total = await memberGroups.CountAsync();
            List<int> pageMemberIds = await memberGroups.OrderByDescending(g => g.maxAccountId)
                .Skip((pageIndex - 1) * pageSize).Take(pageSize)
                .Select(g => g.memberId).ToListAsync();

            var accounts = await _db.depositAccount
                .Where(a => a.valid == 1 && pageMemberIds.Contains(a.member_id))
                .Select(a => new { a.id, a.member_id, a.type, a.sub_type, a.income_amount, a.consume_amount, a.create_date })
                .AsNoTracking().ToListAsync();
            var membersInfo = await _db.member.Where(m => pageMemberIds.Contains(m.id))
                .Select(m => new { m.id, m.real_name, m.gender }).AsNoTracking().ToListAsync();
            var cells = await _db.memberSocialAccount
                .Where(m => pageMemberIds.Contains(m.member_id) && m.valid == 1 && m.type == "cell")
                .Select(m => new { m.member_id, m.num }).AsNoTracking().ToListAsync();

            var items = pageMemberIds.Select(mid =>
            {
                var mi = membersInfo.FirstOrDefault(m => m.id == mid);
                return new
                {
                    memberId = mid,
                    name = mi != null ? mi.real_name : "",
                    gender = mi != null ? mi.gender : "",
                    phone = cells.Where(c => c.member_id == mid).Select(c => c.num).FirstOrDefault() ?? "",
                    accounts = accounts.Where(a => a.member_id == mid).OrderByDescending(a => a.id)
                        .Select(a => new
                        {
                            id = a.id,
                            type = a.type,
                            subType = a.sub_type,
                            income = Math.Round(a.income_amount, 2),
                            consume = Math.Round(a.consume_amount, 2),
                            available = Math.Round(a.income_amount - a.consume_amount, 2),
                            createDate = a.create_date
                        }).ToList()
                };
            }).ToList();

            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { items, total } });
        }

        // 详情：账户 + 会员 + 流水（充值行带 biz_type/biz_id/memo，消费行带关联订单）
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetDepositAccountDetailByStaff(int accountId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await GetStaff(sessionKey, sessionType);
            if (staff == null || staff.title_level < MIN_LEVEL)
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });

            var acct = await _db.depositAccount.Where(a => a.id == accountId)
                .Select(a => new { a.id, a.member_id, a.type, a.sub_type, a.income_amount, a.consume_amount, a.expire_date, a.create_date })
                .AsNoTracking().FirstOrDefaultAsync();
            if (acct == null)
                return Ok(new ApiResult<object>() { code = 1, message = "账户不存在", data = null });

            var mi = await _db.member.Where(m => m.id == acct.member_id)
                .Select(m => new { m.real_name, m.gender }).AsNoTracking().FirstOrDefaultAsync();
            string phone = await _db.memberSocialAccount
                .Where(m => m.member_id == acct.member_id && m.valid == 1 && m.type == "cell")
                .Select(m => m.num).FirstOrDefaultAsync() ?? "";

            var balances = await _db.depositBalance
                .Where(b => b.deposit_id == accountId && b.valid == 1)
                .OrderByDescending(b => b.id)
                .Select(b => new
                {
                    id = b.id,
                    amount = Math.Round(b.amount, 2),
                    isCharge = b.amount > 0,
                    bizType = b.biz_type,
                    bizId = b.biz_id,
                    memo = b.memo,
                    orderId = b.order_id,
                    orderCode = b.order != null ? b.order.code : null,
                    orderType = b.order != null ? b.order.type : null,
                    createDate = b.create_date
                })
                .AsNoTracking().ToListAsync();

            return Ok(new ApiResult<object>()
            {
                code = 0, message = "",
                data = new
                {
                    account = new
                    {
                        id = acct.id,
                        memberId = acct.member_id,
                        name = mi != null ? mi.real_name : "",
                        gender = mi != null ? mi.gender : "",
                        phone = phone,
                        type = acct.type,
                        subType = acct.sub_type,
                        income = Math.Round(acct.income_amount, 2),
                        consume = Math.Round(acct.consume_amount, 2),
                        available = Math.Round(acct.income_amount - acct.consume_amount, 2),
                        expireDate = acct.expire_date,
                        createDate = acct.create_date
                    },
                    balances
                }
            });
        }
    }
}
