using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Aop.Api.Domain;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;
using SnowmeetApi.Services.CoachPlatform;
namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class CareController : ControllerBase
    {
        private readonly ApplicationDBContext _db;
        private readonly IConfiguration _config;
        private readonly IHttpContextAccessor _http;
        public CareController(ApplicationDBContext context, IConfiguration config, IHttpContextAccessor httpContextAccessor)
        {
            _db = context;
            _config = config;
            _http = httpContextAccessor;
        }
        /// <summary>养护订单详情页「修改装备信息」保存时小程序带的场景名（新版和旧版详情页相同）。</summary>
        private const string EquipmentEditScene = "养护订单详情页修改装备信息";

        [NonAction]
        public async Task<Care> UpdateCare(Care care, int? memberId, int? staffId, string scene)
        {
            Care oriCare = await _db.care.Where(c => c.id == care.id)
                .Include(c => c.careImages).AsNoTracking().FirstOrDefaultAsync();
            // 「标签上印的修刃角度」只由 SetEdgeDegree / MarkEdgeLabelPrinted 改：页面上较早读到的装备整份回传时，
            // 不能把「角度改过、标签还没重打」的状态冲掉（也不留下一条假的修改日志）。
            care.label_edge_degree = oriCare?.label_edge_degree;
            // 旧版详情页整份回传不含 member_equipment_id（或传回 <= 0）时保留原关联
            if ((care.member_equipment_id == null || care.member_equipment_id <= 0) && oriCare?.member_equipment_id > 0)
            {
                care.member_equipment_id = oriCare.member_equipment_id;
            }
            MemberEquipment? mergedTarget = oriCare != null
                ? await CareEquipmentMergeService.ResolveMergedTargetAsync(_db, oriCare.member_equipment_id)
                : null;
            string? postedEquip = null;
            string? postedBrand = null;
            string? postedScale = null;
            string? postedSerials = null;
            if (oriCare != null && mergedTarget != null)
            {
                // 已合并装备的历史单：保存时始终保留原 member_equipment_id 与库内历史装备字段（免误写伪差异日志）
                care.member_equipment_id = oriCare.member_equipment_id;
                postedEquip = care.equipment;
                postedBrand = care.brand;
                postedScale = care.scale;
                postedSerials = care.serials;
                care.equipment = oriCare.equipment;
                care.brand = oriCare.brand;
                care.brand_id = oriCare.brand_id;
                care.scale = oriCare.scale;
                care.serials = oriCare.serials;
            }
            // 品牌改没改按品牌算（写修改日志之前就归一）：同一个品牌换种写法保持原来显示的名字，换了且认得出的用该品牌现在的名字，
            // 下面的修改日志、装备列表同步按字符串比才是对的。品牌编号保存时按名字定，不用页面带来的
            else if (oriCare != null)
            {
                BrandCatalog brandCatalog = await BrandCatalog.LoadAsync(_db);
                care.brand = brandCatalog.Canonical(care.equipment, oriCare.equipment, oriCare.brand, care.brand);
                care.brand_id = oriCare.brand_id;
            }
            _db.BrandStaffId = staffId;
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Care>(oriCare, care, memberId, staffId, scene);
            foreach (CoreDataModLog log in logs)
            {
                await _db.coreDataModLog.AddAsync(log);
            }
            for (int i = 0; oriCare.careImages != null && i < oriCare.careImages.Count; i++)
            {
                CareImage oriImage = oriCare.careImages[i];
                if (care.careImages.Where(c => c.id == oriImage.id).ToList().Count <= 0)
                {
                    _db.careImage.Entry(oriImage).State = EntityState.Deleted;
                }
            }
            try
            {
                //care.order = null;
                care.tasks = null;
                care.update_date = DateTime.Now;
                _db.care.Update(care);
                await _db.SaveChangesAsync();
            }
            catch (Exception ex)
            {
                Console.WriteLine(ex.ToString());
                care.update_date = DateTime.Now;
                _db.care.Entry(care).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            // 安检、补传照片、维修留证也走这个保存，回传的是页面上读到的整件装备。「修改装备信息」的保存
            // 照常同步装备列表；其他保存只在订单上原来没填、这次补上时同步，会改掉或清掉已填的值就不同步，
            // 免得没刷新的页面把别处改过的档案写回旧值（用户 2026-11-29）。
            if (oriCare != null && mergedTarget != null)
            {
                if (scene == EquipmentEditScene)
                {
                    await new MemberEquipmentService(_db, _config).SyncMergedCareDetailEditAsync(
                        oriCare, mergedTarget, postedEquip, postedBrand, postedScale, postedSerials, staffId);
                }
            }
            else if (oriCare != null
                && (scene == EquipmentEditScene || MemberEquipmentService.KeepsFilledEquipmentInfo(oriCare, care)))
            {
                await new MemberEquipmentService(_db, _config).SyncCareDetailEditAsync(oriCare, care, staffId);
            }
            care.tasks = await _db.careTask.Where(c => c.care_id == care.id && c.valid == 1).OrderBy(t => t.id)
                .Include(t => t.staff).AsNoTracking().ToListAsync();
            if (mergedTarget != null)
            {
                await CareEquipmentMergeService.ApplyAsync(_db, new[] { care });
            }
            return care;
        }
        [HttpGet]
        public async Task<Care> GetCare(int id)
        {
            // 详情组装会挂入只读订单图，不能改写同一请求中刚用于核销/取消的跟踪实体。
            Care c = await _db.care.AsNoTracking().FirstOrDefaultAsync(c => c.id == id);
            if (c == null)
            {
                return null;
            }
            OrderController _orderHelper = new OrderController(_db, _config, _http);
            if (c.order_id != null)
            {
                c.order = await _orderHelper.GetOrder((int)c.order_id);
            }
            else
            {
                c.order = null;
            }
            c.tasks = await _db.careTask
                .Include(t => t.staff)
                .Include(t => t.terminateStaff)
                .Where(t => t.care_id == c.id && t.valid == 1).OrderBy(t => t.id).AsNoTracking().ToListAsync();
            if (c.order.member != null)
            {
                await _db.member.Entry(c.order.member).Collection(m => m.memberSocialAccounts).LoadAsync();
            }
            return c;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Brand>?>>> UpdateBrandByStaff(string type, string brandName,
            string chineseName, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Brand?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            // 线上旧版小程序拿返回的列表按「英文名和刚输入的完全一样」认新品牌，所以英文名按输入原样传。
            // 输入不合规时和以前一样返回 code 0 和原列表。
            Brand used = await BrandWriter.FindOrCreateAsync(_db, type, brandName, ChinesePart(chineseName), staff.id);
            return Ok(new ApiResult<List<Brand>>()
            {
                code = 0,
                message = "",
                data = await PickableBrandsAsync(type, used?.id)
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<BrandAddResult>>> AddBrandByStaff(string type, string brandName,
            string chineseName, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<BrandAddResult>> Fail(string message)
                => Ok(new ApiResult<BrandAddResult>() { code = 1, message = message, data = null });

            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Fail("没有权限");
            }
            if (!BrandMatchRules.IsSkiType(type))
            {
                return Fail("请先选择装备类型");
            }
            string name = (brandName ?? "").Trim(' ');
            if (name.Length == 0 || name.Contains('/') || BrandMatchRules.IsPlaceholder(name))
            {
                return Fail("请填写正确的英文名称");
            }
            Brand used = await BrandWriter.FindOrCreateAsync(_db, type, brandName, ChinesePart(chineseName), staff.id);
            if (used == null)
            {
                return Fail("品牌名太长或保存失败，没有新增");
            }
            return Ok(new ApiResult<BrandAddResult>()
            {
                code = 0,
                message = "",
                data = new BrandAddResult()
                {
                    used = used,
                    // 认到的品牌现在不叫这个名字，说明输入的是它的旧名字
                    aliasName = string.Equals(used.brand_name.Trim(' '), name, StringComparison.OrdinalIgnoreCase) ? null : name,
                    brands = await PickableBrandsAsync(type, used.id)
                }
            });
        }
        // 手动输入的中文名只取第一个「/」前的部分
        private static string ChinesePart(string chineseName) => (chineseName ?? "").Split('/')[0].Trim();
        // 选品牌的列表：该类型不隐藏的品牌，加上这次手动输入用上的那个（它可能是隐藏的）
        private async Task<List<Brand>> PickableBrandsAsync(string type, int? usedId = null)
        {
            string brandType = (type ?? "").Trim();
            return await _db.brand.Where(b => b.brand_type.Trim().Equals(brandType) && (!b.hidden || b.id == usedId))
                .OrderBy(b => b.brand_name).AsNoTracking().ToListAsync();
        }
        [NonAction]
        public async Task<Series> UpdateSeries(Brand brand, string seriesName, int? staffId)
        {
            seriesName = seriesName.Trim();
            if (seriesName.Equals("") || seriesName.IndexOf("未知") >= 0)
            {
                return null;
            }
            List<Series> sl = await _db.series.Where(s => s.type.Trim().Equals(brand.brand_type.Trim())
                && s.brand_name.Trim().Equals(brand.brand_name.Trim()) && s.serial_name.Trim().Equals(seriesName))
                .AsNoTracking().ToListAsync();
            if (sl.Count > 0)
            {
                return sl[0];
            }
            Series s = new Series()
            {
                brand_name = brand.brand_name.Trim(),
                type = brand.brand_type.Trim(),
                serial_name = seriesName,
                staff_id = staffId
            };
            await _db.series.AddAsync(s);
            await _db.SaveChangesAsync();
            return s;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Brand>>>> GetBrands(string type)
        {
            return Ok(new ApiResult<List<Brand>>()
            {
                code = 0,
                message = "",
                data = await PickableBrandsAsync(type)
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Series>>>> GetSeries(string brand, string type)
        {
            brand = Util.UrlDecode(brand).Trim();
            List<Series> series = await _db.series.Where(s => (s.brand_name.Trim().Equals(brand) && s.type.Trim().Equals(type.Trim())))
                .AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<Series>>()
            {
                code = 0,
                message = "",
                data = series
            });
        }
        [HttpGet("{careId}")]
        public async Task<ActionResult<ApiResult<Care?>>> GetCareByStaff(int careId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Care care = await GetCare(careId);
            if (care == null)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "未找到",
                    data = null
                });
            }
            else
            {
                await CareEquipmentMergeService.ApplyAsync(_db, new[] { care });
                return Ok(new ApiResult<Care?>()
                {
                    code = 0,
                    message = "",
                    data = care
                });
            }
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<Care>>> UpdateCareByStaff([FromBody] Care care, [FromQuery] string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?>
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            scene = Util.UrlDecode(scene);
            var careOrderId = await _db.care.AsNoTracking().Where(c => c.id == care.id).Select(c => c.order_id).FirstOrDefaultAsync();
            var pendingSale = careOrderId == null ? null : await CareCardSaleService.GetLinkedRetailAsync(_db, careOrderId.Value);
            if (pendingSale != null && pendingSale.dealed != 1)
                return Ok(new ApiResult<Care?> { code = 1, message = "购卡尚未结算完成，请先完成购卡再修改装备", data = null });
            care = await UpdateCare(care, null, staff.id, scene);
            // 新品牌在保存时已经按名字建好（见 Data/BrandIdStamping），这里只补录它名下的型号系列
            if (care.brand_id != null && care.series != null)
            {
                Brand brand = (await BrandCatalog.LoadAsync(_db)).Find(care.brand_id);
                if (brand != null)
                {
                    await UpdateSeries(brand, care.series, staff.id);
                }
            }
            return Ok(new ApiResult<Care>()
            {
                code = 0,
                message = "",
                data = care
            });
        }
        [HttpGet]
        public ActionResult<ApiResult<List<string>>> GetOthersService(string type)
        {
            type = Util.UrlDecode(type).Trim();
            switch (type)
            {
                case "双板":
                    return Ok(new ApiResult<List<string>>()
                    {
                        code = 0,
                        message = "",
                        data = Enum.GetNames(typeof(Care.SkiService)).ToList()
                    });
                case "单板":
                    return Ok(new ApiResult<List<string>>()
                    {
                        code = 0,
                        message = "",
                        data = Enum.GetNames(typeof(Care.BoardService)).ToList()
                    });
                default:
                    return Ok(new ApiResult<List<string>>()
                    {
                        code = 1,
                        message = "未知的器材类型",
                        data = new List<string>()
                    });
            }
        }
        /// <summary>
        /// 养护服务分类。按 category.code 查出当前 id —— code 稳定、id 会变。
        /// 返回 (id, code)：商品两边都可能挂（老数据只有 category_id，
        /// 新建的两个都写），所以筛选时两个条件取或。
        /// </summary>
        [NonAction]
        private async Task<(int? id, string code)> ResolveCareCategory()
        {
            string code = CareProductRules.CareCategoryCode;
            int? id = await _db.category.AsNoTracking()
                .Where(c => c.code == code && c.valid == 1)
                .Select(c => (int?)c.id).FirstOrDefaultAsync();
            return (id, code);
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Product>?>>> GetCareProducts(int shopId)
        {
            DateTime currentDate = DateTime.Now.Date;
            var (careCatId, careCatCode) = await ResolveCareCategory();
            List<Models.Product> products = await _db.product
                .Include(p => p.productTicketTemplate)
                .Where(p => (p.category_id == careCatId || p.category_code == careCatCode)
                && ((int)p.shop_id) == shopId
                && p.valid == 1 && (p.end_date == null || ((DateTime)p.end_date).Date >= currentDate)
                )
                .AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<Models.Product>?>()
            {
                code = 0,
                message = "",
                data = products
            });
        }
        // 2026-08-19：门店匹配改为 shop_id 关联 shop_list。
        //
        // 原来是 product.shop 与传入店名**双向子串**匹配
        // （p.shop.IndexOf(shop) >= 0 || shop.IndexOf(p.shop) >= 0）：
        // 商品 137~143 的 shop 存的是"万龙"，靠"万龙服务中心"包含"万龙"才蒙对。
        // 任何一边改个写法（"万龙店"、"万龙服务中心 "）就会静默失配，
        // GetProduct 返回 null → CalcCharge 的 commonCharge 变成 0，养护直接免费，且没有任何报错。
        //
        // 配套数据修正见 sql/2026-08-19_product_shop_id_fix.sql（137~143、715 的 shop_id 改成 1
        // 万龙服务中心；它们原本指向 10 万龙体验中心，而那个店的 care 标志是 0，根本不做养护）。
        // **那段 SQL 必须先于本版本部署**，否则万龙服务中心一个商品都匹配不到。
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Product>?>>> GetProducts(string shop)
        {
            shop = CarePricingRules.ResolveCareShop(shop);
            int? shopId = await _db.shop.AsNoTracking()
                .Where(s => s.name.Trim() == shop).Select(s => (int?)s.id).FirstOrDefaultAsync();
            // 店名在 shop_list 里查不到就没有商品可匹配。返回空列表与"该店没配养护商品"同义，
            // 上层 CalcCharge 会算出 0 —— 与改造前店名对不上时的结果一致。
            var (careCatId, careCatCode) = await ResolveCareCategory();
            List<Models.Product> products = shopId == null
                ? new List<Models.Product>()
                : await _db.product
                    .Where(p => p.shop_id == shopId
                        && (p.category_id == careCatId || p.category_code == careCatCode)
                        && p.valid == 1)
                    .OrderBy(p => p.sale_price).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<Models.Product>?>()
            {
                code = 0,
                message = "",
                data = products
            });
        }
        // 挑商品：**服务组合从 care 表读，商品表只提供价格**。
        // 口径收在 CarePricingRules（修刃/热打蜡各算一项，机打蜡与刮蜡不计费），
        // 由 CarePricingRulesTests 按生产库实付价格逐条锁死。
        //
        // 2026-08-19 之前这里是几十行商品名关键词匹配（IndexOf("修刃打蜡") / IndexOf("立等") …）。
        // 商品目录改名成 双项/单项/双项加急/单项加急 之后那些关键词一个都命中不了，
        // 所有非次卡养护单的服务费会静默变成 0，且不报任何错。
        [NonAction]
        public async Task<Models.Product?> GetProduct(string shop, Care care)
        {
            List<Models.Product> products = ((ApiResult<List<Models.Product>>)((OkObjectResult)(await GetProducts(shop)).Result).Value).data;
            Models.Product product = CarePricingRules.MatchProduct(products, care);
            if (product != null)
            {
                return product;
            }
            // 兜底：非雪季养护原来是在这里写死 330 返回一个 id = 0 的假商品的。
            // 假商品让针对真商品 715「非雪季养护」配的券规则永远匹配不上，
            // 非雪季养护券（模板17，一口价 0）因此从没生效过 —— 2026-08-19 改成正常查商品表。
            //
            // 只有万龙服务中心配了 715，这是对的：**南山和崇礼旗舰店不接非雪季养护的订单**
            // （2026-08-19 用户确认），别给它们补建这个商品。
            // 这条兜底因此正常情况下不会触发，留着纯粹是防呆——万一哪天误配出这种单，
            // 宁可按 330 收也不要静默变成 0 元。
            if (CarePricingRules.ResolveProductName(care) == CarePricingRules.SummerProductName)
            {
                return new Models.Product() { id = 0, sale_price = 330, valid = 1 };
            }
            return null;
        }

        // 养护服务费定价（真理之源，CalcCareCharge 开单实时计费与 PlaceCareOrder 下单落库共用）：
        // 会员卡按覆盖项目抵扣、卡外项目及加急按门店价补差 / 质保招待 0 / summer 330（GetProduct 内置）
        // / 其余 GetProduct 按 shop_id + 服务项匹配商品取 sale_price，再按券的商品优惠规则调整。
        // 例外：机打蜡季卡（含未标热蜡的普通打蜡季卡）升级热蜡/加修刃与券12模板同价。
        //
        // 2026-08-18：券的优惠口径统一收到 TicketTemplateRules.ResolveProductDiscount，
        // 一口价 > 折扣率 > 立减金额。此前只读 fixed_price，券16 的立减 双项30/单项20 是这里
        // 按 template_id == 16 硬编码的（且不看门店）；现在改为读 product_ticket_template.discount_amount。
        // 表里没配到规则时回退到那套老写死规则（CarePricingRules.LegacyTicketDiscount），
        // 所以漏配门店的商品也不会让顾客的券白拿。
        //
        // 2026-10-30：万龙服务中心「只选了刮蜡」按一口价收（老会员 80 / 其他 100，见 CarePricingRules.ScrapeOnly*），
        // 券不参与（没有商品可匹配，本来也没有优惠）；memberId 只用来判定老会员，不传 = 没有会员 = 100。
        [NonAction]
        public async Task<(double commonCharge, double ticketDiscount)> CalcCharge(string shop, Care care, Ticket? ticket, PunchCard? card = null, int? memberId = null)
        {
            if (care.use_card || care.warranty || care.entertain)
            {
                // 机打蜡季卡：默认机打蜡免费（无匹配产品 → 0）；升级热蜡/加修刃按当前服务匹配产品，
                // 再套券12模板的商品优惠规则——与使用免费打蜡券完全同一套加价规则
                if (care.use_card && !care.warranty && !care.entertain
                    && card != null && (CareCardRules.IsMachineWaxSeasonCard(card.total, card.card_name)
                        || (card.card_name ?? "").IndexOf("机打蜡") >= 0))
                {
                    Models.Product upProduct = await GetProduct(shop, care);
                    if (upProduct == null)
                    {
                        return (0, 0);
                    }
                    double upCharge = upProduct.sale_price;
                    TicketTemplate tpl12 = await _db.ticketTemplate.Where(t => t.id == 12)
                        .Include(t => t.productTicketTemplates).ThenInclude(p => p.product)
                        .AsNoTracking().FirstOrDefaultAsync();
                    if (tpl12 != null)
                    {
                        ProductTicketTemplate rule = TicketTemplateRules
                            .MatchProductRule(tpl12.productTicketTemplates, upProduct.id);
                        var (cardCharge, cardDiscount) = TicketTemplateRules
                            .ResolveProductDiscount(rule, upCharge);
                        // 季卡升级只调服务费，不走券减免那一路（这里没有券）
                        upCharge = cardCharge - cardDiscount;
                    }
                    return (upCharge, 0);
                }
                if (care.use_card && !care.warranty && !care.entertain && card != null)
                {
                    var benefit = new CareCardPreviewItem
                    {
                        name = card.card_name ?? "", total = card.total, projectCount = card.care_project_count,
                        requiresBinding = CareCardRules.RequiresEquipmentBinding(card.total, card.card_name)
                    };
                    var pricing = await CareCardSaleService.ExtraServiceChargeAsync(this, shop, benefit, care,
                        CareCardRules.HasCoveredService(benefit, care));
                    return (pricing.charge, 0);
                }
                return (0, 0);
            }
            if (CarePricingRules.AppliesScrapeOnlyPrice(shop, care))
            {
                double scrapePrice = CarePricingRules.ScrapeOnlyPrice(await MemberConsumption.HasPaidOrderAsync(_db, memberId));
                // 开板刮蜡券（封板取板后发的）整笔抵掉这口价：服务费照常显示，券减免等额，这件装备 0 元。
                // 券能不能用（会员、有效期、是否单刮蜡）已由 CarePricingRules.ApplyScrapeOnlyBenefitRules 在定价前把过关，
                // 走到这里还挂着的 20 号券就是可用的；其余券在到这之前就被摘掉了
                double scrapeDiscount = ticket != null && ticket.template_id == CarePricingRules.BoardScrapeTicketTemplateId
                    ? scrapePrice : 0;
                return (scrapePrice, scrapeDiscount);
            }
            Models.Product product = await GetProduct(shop, care);
            double commonCharge = product == null ? 0 : product.sale_price;
            double ticketDiscount = 0;
            if (ticket != null && product != null && ticket.template != null)
            {
                ProductTicketTemplate rule = TicketTemplateRules
                    .MatchProductRule(ticket.template.productTicketTemplates, product.id);
                if (TicketTemplateRules.HasAnyDiscount(rule))
                {
                    (commonCharge, ticketDiscount) = TicketTemplateRules
                        .ResolveProductDiscount(rule, commonCharge);
                }
                else
                {
                    // 表里没给这个商品配规则（或配了但三个优惠字段都空）→ 回退到
                    // 2026-08-18 之前写死在这里的老规则，免得顾客拿着券却一分不减。
                    ticketDiscount = CarePricingRules
                        .LegacyTicketDiscount(ticket.template_id, care, commonCharge);
                }
            }
            return (commonCharge, ticketDiscount);
        }
        // 有收费项目但找不到该店的商品时的提示（开单页预览和下单共用）：养板的价目只配在万龙服务中心，
        // 别的门店选养板要明说「没有养板价目」，而不是笼统的「未配置养护价格」让店员以为是系统坏了
        [NonAction]
        public static string MissingPriceMessage(Care care)
        {
            return care != null && care.maintain_board == 1
                ? "当前门店没有养板价目，请核对门店（养板目前只在万龙服务中心 / 体验中心开单）"
                : "当前门店未配置养护价格，请核对门店";
        }
        // 学员卡（某某教练的学员卡，2026-10-30）：店员在开单页「优惠券/卡」弹层里选的那张，落 care.coach_card_id。
        // 与券、会员卡互斥（同一件装备只能选一个）；不做自动比价，选哪个用哪个。
        // 学员卡只作用于养护服务费里单项/双项的基础价：维修费不打折，加急加价不打折；
        // 质保/招待/非雪季养护/没有计费项的单不享受（卡不报错，只是没有优惠）。
        // 有卡种的会员卡按当前卡种权益计价；历史无卡种的卡仍使用领取快照。
        [NonAction]
        public async Task<(double commonCharge, double ticketDiscount, CoachCareQuote? coach)> CalcChargeWithCoach(
            string shop, Care care, Ticket? ticket, PunchCard? card, int? memberId)
        {
            if (care.coach_card_id == null)
            {
                var (c0, t0) = await CalcCharge(shop, care, ticket, card, memberId);
                return (c0, t0, null);
            }
            if (ticket != null || card != null || care.use_card || !string.IsNullOrWhiteSpace(care.ticket_code))
            {
                throw new InvalidOperationException("学员卡不能与优惠券、会员卡同时使用，请只选一个");
            }
            if (memberId == null)
            {
                throw new InvalidOperationException("散客不能使用学员卡，请先登记会员");
            }
            CoachPricingService coachPricing = new CoachPricingService(_db);
            CoachCard? coachCard = await coachPricing.GetEffectiveCardAsync(care.coach_card_id.Value, memberId.Value, DateTime.Now);
            if (coachCard == null)
            {
                throw new InvalidOperationException("所选学员卡已不可用（不属于该会员、已撤销或已过期），请重新选择");
            }
            var (commonCharge, _) = await CalcCharge(shop, care, null, null, memberId);
            return (commonCharge, 0, await BuildCoachQuoteAsync(shop, care, coachCard, commonCharge));
        }

        // 学员卡报价：不校验卡的有效性（调用方负责）。质保/招待/非雪季养护/没有服务费的单不享受，返回 null。
        // 加急单：教练价只作用于不含加急加价的单/双项基础价；没有加急商品的店按非加急价收，加价为 0。
        [NonAction]
        public async Task<CoachCareQuote?> BuildCoachQuoteAsync(string shop, Care care, CoachCard coachCard, double commonCharge)
        {
            if (care.warranty || care.entertain || !string.IsNullOrWhiteSpace(care.summer) || commonCharge <= 0)
            {
                return null;
            }
            double basePrice = commonCharge;
            if (care.urgent == 1)
            {
                Care nonUrgent = new Care
                {
                    equipment = care.equipment, need_edge = care.need_edge, need_wax = care.need_wax, free_wax = care.free_wax,
                    need_unwax = care.need_unwax, summer = care.summer, biz_type = care.biz_type, urgent = 0
                };
                Models.Product? baseProduct = await GetProduct(shop, nonUrgent);
                if (baseProduct != null)
                {
                    basePrice = Math.Min(baseProduct.sale_price, commonCharge);
                }
            }
            return await new CoachPricingService(_db).QuoteCareAsync(coachCard, shop, care, commonCharge, basePrice);
        }

        // 季卡是否「还没开卡」：三项装备信息都为空 = 尚未绑定到具体装备，第一次用它养护时才绑。
        // 判定口径必须与前端 care_recept_form 的「即将开卡」提示一致，否则会出现
        // 「界面提示要开卡、生效时却没写」或反过来的情况。
        // serial 不参与判定（CLAUDE.md：serial 暂不参与限制，很多装备本来就没序列号）。
        [NonAction]
        public static bool IsSeasonCardUnbound(PunchCard card)
        {
            if (card == null || card.total != null)
            {
                return false;   // 只有季卡（total=NULL 不限次数）才有开卡这回事
            }
            return string.IsNullOrWhiteSpace(card.equip_type)
                && string.IsNullOrWhiteSpace(card.equip_brand)
                && string.IsNullOrWhiteSpace(card.equip_scale);
        }

        // 本次养护的装备信息是否够写进卡：类型/品牌/长度三项齐全才算。
        // 缺一项就不开卡——写进去一张残缺的绑定，这张季卡以后就再也匹配不上任何装备了
        [NonAction]
        public static bool HasFullEquipInfo(Care care)
        {
            return care != null
                && !string.IsNullOrWhiteSpace(care.equipment)
                && !string.IsNullOrWhiteSpace(care.brand)
                && !string.IsNullOrWhiteSpace(care.scale);
        }

        // 按所选券/卡推导默认服务项（换券/换卡时刻调用）：先清空服务项再套默认，
        // 与前端「更改券/卡先清空已选服务」同一口径。规则：双项卡 → 修刃+热蜡+刮蜡；
        // 机打蜡季卡及未标热蜡的普通打蜡季卡 → 机打蜡；券12 → 机打蜡；券17/18 → 非雪季 now/later。
        // 「是不是双项卡」优先看 punch_card.care_project_count（商品维护页定义、发卡时复制过来），
        // 该字段为空的历史卡才回退到「卡名含双项」的老口径。
        [NonAction]
        public void ApplyDefaultServices(Care care, PunchCard card, Ticket ticket)
        {
            care.need_edge = 0;
            care.edge_degree = null;
            care.need_wax = 0;
            care.need_unwax = 0;
            care.seal_board = 0;
            care.maintain_board = 0;
            care.free_wax = 0;
            care.summer = null;
            if (care.biz_type == "非雪季养护")
            {
                care.biz_type = null;
            }
            if (card != null)
            {
                string name = (card.card_name ?? "").Trim();
                bool isDoubleProject = card.care_project_count != null
                    ? card.care_project_count == 2
                    : name.IndexOf("双项") >= 0;   // 历史卡没有该字段，回退老口径
                if (CareCardRules.IsMachineWaxSeasonCard(card.total, name) || name.IndexOf("机打蜡") >= 0)
                {
                    care.free_wax = 1;
                }
                else if (isDoubleProject)
                {
                    care.need_edge = 1;
                    care.edge_degree = "89";
                    care.need_wax = 1;
                    care.need_unwax = 1;
                }
            }
            else if (ticket != null)
            {
                switch (ticket.template_id)
                {
                    case 12:
                        care.free_wax = 1;
                        break;
                    case CarePricingRules.BoardScrapeTicketTemplateId:
                        // 开板刮蜡券：选了就是只刮蜡（封板的板子来开板），其余项目店员需要再加
                        care.need_unwax = 1;
                        break;
                    case 17:
                        care.summer = "now";
                        care.biz_type = "非雪季养护";
                        break;
                    case 18:
                        care.need_edge = 1;
                        care.edge_degree = "89";
                        care.need_wax = 1;
                        care.need_unwax = 1;
                        care.summer = "later";
                        care.biz_type = "非雪季养护";
                        break;
                }
            }
        }
        // 开单页实时计费请求：每次界面操作都提交当前界面的全量状态——
        // 店铺 / 会员 / care（装备信息、服务项、券码、use_card、card_id/card_name、附加费、减免）。
        // 卡选择跟着单件装备（care）走，不在订单级，所以卡信息只在 care 内、不设平级字段。
        // changedField = 本次界面操作改动的字段名（need_wax/free_wax/need_edge/summer 等），
        // 服务联动规则按它判定（联动是事件语义：开热蜡带上刮蜡 ≠ 开着热蜡手动关刮蜡）
        public class CalcCareChargeRequest
        {
            public string shop { get; set; }
            public int? memberId { get; set; }
            public bool deriveServices { get; set; } = false;
            public string? changedField { get; set; } = null;
            public Care care { get; set; }
        }
        // 服务项联动规则（真理之源，前端不再本地联动；未来新增联动只改这里）：
        // 开/关热蜡 → 刮蜡跟随（封板清掉，默认刮蜡）；开热蜡与机打蜡、养板互斥；开机打蜡清热蜡/养板/刮蜡/封板；
        // 开/关养板 → 与热蜡同一套：开 = 换掉热蜡 / 机打蜡、默认带刮蜡，关 = 刮蜡 / 封板一并清掉；非雪季没有养板；
        // 有热蜡或养板时刮蜡与封板二选一（CareSealRules）；
        // 开修刃默认角度 89；非雪季 later→修刃+热蜡+刮蜡 / now→清三项，非雪季下取消立等，且不能封板、没有养板
        [NonAction]
        public void ApplyServiceLinkage(Care care, string changedField)
        {
            switch (changedField)
            {
                case "need_wax":
                    if (care.need_wax == 1)
                    {
                        care.maintain_board = 0;
                        care.free_wax = 0;
                    }
                    else if (care.maintain_board == 1)
                    {
                        // 热蜡本来就关着、养板开着：养板的刮蜡 / 封板不能被这次事件带掉
                        break;
                    }
                    care.need_unwax = care.need_wax;
                    care.seal_board = 0;
                    break;
                case "maintain_board":
                    if (care.maintain_board == 1)
                    {
                        if (!string.IsNullOrWhiteSpace(care.summer))
                        {
                            // 非雪季没有养板
                            care.maintain_board = 0;
                            care.seal_board = 0;
                            break;
                        }
                        care.need_wax = 0;
                        care.free_wax = 0;
                        care.need_unwax = 1;
                        care.seal_board = 0;
                    }
                    else
                    {
                        care.need_unwax = 0;
                        care.seal_board = 0;
                    }
                    break;
                case "need_unwax":
                    // 有热蜡 / 养板：刮蜡关掉 = 改成封板，刮蜡打开 = 取消封板；没有它们不能封板
                    care.seal_board = CareSealRules.HasWaxService(care) && care.need_unwax != 1 ? 1 : 0;
                    break;
                case "seal_board":
                    if (care.seal_board == 1)
                    {
                        if (CareSealRules.CanSeal(care))
                        {
                            care.need_unwax = 0;
                        }
                        else
                        {
                            care.seal_board = 0;
                        }
                    }
                    else if (CareSealRules.HasWaxService(care))
                    {
                        care.need_unwax = 1;
                    }
                    break;
                case "free_wax":
                    if (care.free_wax == 1)
                    {
                        care.need_wax = 0;
                        care.maintain_board = 0;
                        care.need_unwax = 0;
                        care.seal_board = 0;
                    }
                    break;
                case "need_edge":
                    if (care.need_edge == 1 && string.IsNullOrWhiteSpace(care.edge_degree))
                    {
                        care.edge_degree = "89";
                    }
                    break;
                case "summer":
                    care.seal_board = 0;
                    care.maintain_board = 0;
                    CarePricingRules.NormalizeSummerServices(care);
                    break;
            }
        }
        // 开单页实时计费：POST 全量状态（见 CalcCareChargeRequest），服务端算服务费与券16减免。
        // deriveServices=true（换券/换卡时传）：先按新选择推导服务项再计价，
        // 响应 services 返回最终服务项供前端回填（如机打蜡季卡 → 机打蜡）；平时项目开关计价不传，不动服务项
        [HttpPost]
        public async Task<ActionResult<ApiResult<object>>> CalcCareCharge([FromBody] CalcCareChargeRequest req,
            string sessionKey = "", string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            Care care = req == null ? null : req.care;
            string shop = req == null ? null : req.shop;
            if (care == null || string.IsNullOrWhiteSpace(shop))
            {
                return Ok(new ApiResult<object>() { code = 1, message = "参数为空", data = null });
            }
            int? memberId = req.memberId;
            // 卡选择跟着 care 走：卡 id 取 care.card_id（DB 实体列，随草稿持久化）
            int? cardId = care.card_id;
            Ticket ticket = null;
            if (care.ticket_code != null && care.ticket_code.Trim() != "")
            {
                ticket = await _db.ticket.Where(t => t.code == care.ticket_code && t.valid == 1 && t.used == 0)
                    .Include(t => t.template).ThenInclude(p => p.productTicketTemplates).ThenInclude(p => p.product)
                    .AsNoTracking().FirstOrDefaultAsync();
            }
            PunchCard card = null;
            if (cardId != null)
            {
                card = await _db.punchCard.Where(c => c.id == cardId).AsNoTracking().FirstOrDefaultAsync();
                if (card != null && memberId != null && card.member_id != memberId)
                {
                    card = null;   // 卡不属于该会员，忽略
                }
                if (card != null && (card.is_refund || card.refund_pending))
                {
                    card = null;   // 已退款的卡钱已退回顾客，不再享受卡权益（不参与定价）
                }
            }
            if (req.deriveServices)
            {
                // 换券/换卡：按新选择推导默认服务项
                ApplyDefaultServices(care, card, ticket);
            }
            else if (!string.IsNullOrWhiteSpace(req.changedField))
            {
                // 普通界面操作：按本次改动字段应用服务联动
                ApplyServiceLinkage(care, req.changedField.Trim());
            }
            // 非雪季养护项目固定：每次计价都收敛，不依赖 changedField（那次响应可能被开单页丢弃）
            CarePricingRules.NormalizeSummerServices(care);
            // 刮蜡 / 封板 收敛到合法组合（有热蜡时二选一、默认刮蜡；不能封板的清零），响应里的 care 以此为准
            CareSealRules.Normalize(care);
            // 只选了刮蜡：一口价不叠加任何优惠，已选的券 / 会员卡 / 学员卡先摘掉（前端据 benefitsCleared 同步清除并提示）。
            // 唯一例外是可用的开板刮蜡券：它专抵这口价，留下；抵不了的开板刮蜡券（别的门店 / 不是单刮蜡 / 已用 / 非本人）
            // 也在这里摘掉不核销，响应 boardTicketRemoved = true
            Ticket? selectedTicket = string.IsNullOrWhiteSpace(care.ticket_code) ? null
                : await _db.ticket.Where(t => t.code == care.ticket_code).AsNoTracking().FirstOrDefaultAsync();
            var benefitRules = CarePricingRules.ApplyScrapeOnlyBenefitRules(shop, care, selectedTicket, memberId, DateTime.Now);
            bool benefitsCleared = benefitRules.BenefitsCleared;
            bool boardTicketRemoved = benefitRules.BoardTicketRemoved;
            // 养板只认老顾客券：其余券 / 会员卡 / 学员卡先摘掉（同样靠 benefitsCleared 让前端同步清除并提示）
            if (CarePricingRules.ClearBenefitsForMaintainBoard(care, selectedTicket))
            {
                benefitsCleared = true;
            }
            if (benefitsCleared)
            {
                card = null;
            }
            if (string.IsNullOrWhiteSpace(care.ticket_code))
            {
                ticket = null;
            }
            double commonCharge, ticketDiscount;
            CoachCareQuote? coach;
            try { (commonCharge, ticketDiscount, coach) = await CalcChargeWithCoach(shop.Trim(), care, ticket, card, memberId); }
            catch (InvalidOperationException e)
            {
                return Ok(new ApiResult<object> { code = 1, message = e.Message, data = null });
            }
            // 有收费项目但找不到该店的商品时，不能把缺配置误当成免费养护。
            if (commonCharge == 0 && !care.use_card && !care.warranty && !care.entertain
                && CarePricingRules.CountChargeableItems(care) > 0
                && await GetProduct(shop.Trim(), care) == null)
            {
                return Ok(new ApiResult<object>()
                {
                    code = 1, message = MissingPriceMessage(care), data = null
                });
            }
            care.common_charge = commonCharge;
            if (ticketDiscount > 0 && care.discount < ticketDiscount)
            {
                // 券16 减免取「保底」不取「覆盖」（与 PlaceCareOrder 同口径）：选券自动带出券面减免，
                // 店员之后手动加大的减免（如老板临时再让利）保留，不被重算碾回券面值；低于券面才补齐
                care.discount = ticketDiscount;
            }
            if (coach != null && coach.discount > 0 && care.discount < coach.discount)
            {
                // 学员卡优惠同样取「保底」：店员手动加大的减免保留，低于卡面才补齐
                care.discount = coach.discount;
            }
            // 返回整个 care：联动/推导后的服务项 + 计费结果都在其中，前端以此为真理之源回填
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { commonCharge, ticketDiscount, care, coach, benefitsCleared, boardTicketRemoved }
            });
        }
        [NonAction]
        public async Task ValidateCardBalances(IReadOnlyCollection<Care> cares, int? memberId = null, bool lockCards = false)
        {
            foreach (var group in cares.Where(c => !c.is_cancel && c.task_flow_code == null && c.use_card && c.card_id != null)
                .GroupBy(c => c.card_id.Value).OrderBy(g => g.Key))
            {
                if (lockCards) await CareCardSaleService.LockAsync(_db, "punch-card:" + group.Key);
                var card = lockCards
                    ? await _db.punchCard.AsTracking().FirstOrDefaultAsync(c => c.id == group.Key)
                    : await _db.punchCard.AsNoTracking().FirstOrDefaultAsync(c => c.id == group.Key);
                if (lockCards && card != null) await _db.Entry(card).ReloadAsync();
                if (card == null || card.is_refund || card.refund_pending || (memberId != null && card.member_id != memberId))
                {
                    if (lockCards) throw new InvalidOperationException("所选会员卡已不可用，请重新选择");
                    continue; // 下单时原有定价逻辑会清除无效/不属于顾客的卡。
                }
                var careIds = group.Select(c => c.id).ToList();
                var used = await _db.punchCardUsed.AsNoTracking().Where(u => u.card_id == card.id && u.biz_type == "养护"
                    && u.valid && careIds.Contains(u.biz_id)).Select(u => u.biz_id).ToListAsync();
                int required = careIds.Count(id => !used.Contains(id));
                if (card.total != null && card.remaining < required)
                    throw new InvalidOperationException("「" + card.card_name + "」剩余次数不足，本单需要" + required + "次");
            }
        }

        // 养板的工序（用户 2026-11-10）：养板打蜡1 → 养板刮蜡1 → 养板打蜡2 → 养板刮蜡2 → 养板打蜡3
        public static readonly string[] CareMaintainBoardSteps = { "养板打蜡1", "养板刮蜡1", "养板打蜡2", "养板刮蜡2", "养板打蜡3" };

        [HttpGet]
        public async Task EffectCareOrder(int orderId)
        {
            await using var transaction = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            try
            {
                await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
                await EffectCareOrderCore(orderId);
                if (transaction != null) await transaction.CommitAsync();
            }
            catch
            {
                if (transaction != null)
                {
                    await transaction.RollbackAsync();
                    // 上层回调还会保存错误日志，回滚不能留下待写入的业务实体。
                    _db.ChangeTracker.Clear();
                }
                throw;
            }
            if (transaction != null)
            {
                await transaction.DisposeAsync();
                await new FoodVoucherService(_db, _config, _http).DispatchAsync("care_paid", orderId);
            }
        }

        private async Task EffectCareOrderCore(int orderId)
        {
            var retail = await CareCardSaleService.GetLinkedRetailAsync(_db, orderId);
            if (retail != null)
            {
                double paid = await _db.orderPayment.Where(p => p.order_id == retail.id && p.valid == 1 && p.status == "支付成功" && p.is_debt == 0).SumAsync(p => p.amount);
                if (Math.Round(paid, 2) < Math.Round(retail.total_amount, 2)) throw new InvalidOperationException("请先付清关联购卡订单");
                if (await _db.care.AnyAsync(c => c.order_id == orderId && c.use_card && c.card_id == null && !c.is_cancel))
                    throw new InvalidOperationException("购卡处理中，请等待自动发卡核销");
            }
            Models.Order order = await _db.order.Where(o => o.id == orderId)
                .Include(o => o.cares).AsTracking().FirstOrDefaultAsync();
            if (order == null)
            {
                return;
            }
            if (order.closed == 1) throw new InvalidOperationException("订单已关闭，不能核销养护");
            // 与养护生效同一事务写入事件，提交后立即发券。
            bool newlyActivated = order.type == "养护" && order.shop?.Trim() == "万龙服务中心"
                && (order.cares ?? new List<Care>()).Any(c => c.valid == 1 && !c.is_cancel && c.task_flow_code == null);
            // 他人储值支付：选的时候先开工但还没收到钱，餐券事件等付清（dealed = 1）再写，只写一次。
            if (await CareProxyDepositService.ExistsAsync(_db, orderId))
                newlyActivated = order.dealed == 1 && order.type == "养护" && order.shop?.Trim() == "万龙服务中心"
                    && (order.cares ?? new List<Care>()).Any(c => c.valid == 1 && !c.is_cancel)
                    && !await _db.coreDataModLog.AsNoTracking().AnyAsync(l => l.table_name == "food_voucher_care_payment"
                        && l.field_name == "ready" && l.key_value == orderId);
            await ValidateCardBalances(order.cares ?? new List<Care>(), lockCards: true);
            // 散客单开始无 member_id、后续扫码支付绑定会员后生效时，幂等补入会员装备列表。
            // 只同步第一次生效（还没有任务编号）且还没有装备号的装备：每次支付成功都会再走到这里，
            // 已有装备号的再同步一遍，会把订单上的旧值写回装备列表，冲掉之后改过的装备档案。
            List<Care> unlinkedCares = (order.cares ?? new List<Care>())
                .Where(c => !c.is_cancel && c.task_flow_code == null
                    && (c.member_equipment_id == null || c.member_equipment_id <= 0))
                .ToList();
            if (order.member_id != null && unlinkedCares.Count > 0)
            {
                await new MemberEquipmentService(_db, _config).SyncOrderEquipmentsAsync(order, unlinkedCares, order.staff_id, "养护订单生效");
            }
            List<Care>? todayCareList = null;
            for (int i = 0; order.cares != null && i < order.cares.Count; i++)
            {
                Care care = order.cares[i];
                if (care.is_cancel || care.task_flow_code != null) continue;
                string? taskFlowCode = null;
                if (todayCareList == null)
                {
                    todayCareList = await _db.care.Include(c => c.order)
                        .Where(c => c.id < care.id && c.valid == 1 && c.order.valid == 1 && c.order.type == "养护"
                        && c.task_flow_code != null && c.order.biz_date.Date == DateTime.Now.Date
                        && c.order.shop == order.shop).AsNoTracking().ToListAsync();
                }
                string[] orderCodeArr = order.code.Split('_');
                taskFlowCode = orderCodeArr[0] + '-' + orderCodeArr[2] + '-' + (todayCareList.Count + i + 1).ToString().PadLeft(3, '0');
                _db.care.Update(care);
                care.task_flow_code = taskFlowCode;
                CareTask taskSafe = new CareTask()
                {
                    id = 0,
                    care_id = care.id,
                    task_name = "安全检查",
                    sort = 10,
                    create_date = DateTime.Now
                };
                await _db.careTask.AddAsync(taskSafe);
                if (care.biz_type == "非雪季养护")
                {
                    TicketController _tHelper = new TicketController(_db, _config);
                    if (care.summer != null)
                    {
                        Ticket ticketSummer = await _tHelper.GenerateTicketByAction(17, (int)care.order.member_id, 1, care.order.id, "非雪季养护", "");
                        Ticket ticketSummerDouble = await _tHelper.GenerateTicketByAction(18, (int)care.order.member_id, 1, care.order.id, "非雪季养护", "");
                        if (care.summer == "now")
                        {
                            ticketSummer.used = 1;
                            ticketSummer.used_time = DateTime.Now;
                            ticketSummerDouble.used = 0;
                            ticketSummerDouble.used_time = null;
                            CareTask taskEdge = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "修刃",
                                memo = care.edge_degree == null ? "89" : care.edge_degree.ToString(),
                                sort = 20,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskEdge);
                            CareTask taskWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "热蜡",
                                memo = "",
                                sort = 40,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskWax);
                            CareTask taskSummer = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "寄存或快递",
                                memo = "",
                                sort = 50,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskSummer);
                            CareTask taskUnWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "刮蜡",
                                memo = "",
                                sort = 60,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskUnWax);
                            CareTask taskFinish = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "发板",
                                sort = 60,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskFinish);

                        }
                        else if (care.summer == "later")
                        {
                            ticketSummer.used = 0;
                            ticketSummer.used_time = null;
                            ticketSummerDouble.used = 1;
                            ticketSummerDouble.used_time = DateTime.Now;

                            CareTask taskEdge = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "修刃",
                                memo = care.edge_degree == null ? "89" : care.edge_degree.ToString(),
                                sort = 20,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskEdge);
                            CareTask taskWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "热蜡",
                                memo = "",
                                sort = 30,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskWax);
                            CareTask taskUnWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "刮蜡",
                                memo = "",
                                sort = 40,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskUnWax);
                            CareTask taskFinish = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "发板",
                                sort = 50,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskFinish);
                        }
                        ticketSummer.biz_type = "养护";
                        ticketSummer.biz_id = care.id;
                        ticketSummer.member_id = care.order.member_id;
                        ticketSummer.valid = 1;
                        ticketSummerDouble.biz_type = "养护";
                        ticketSummerDouble.biz_id = care.id;
                        ticketSummerDouble.member_id = care.order.member_id;
                        ticketSummerDouble.valid = 1;
                        _db.ticket.Entry(ticketSummer).State = EntityState.Modified;
                        _db.ticket.Entry(ticketSummerDouble).State = EntityState.Modified;
                    }
                    else
                    {
                        Ticket ticket = await _db.ticket.Where(t => t.code == care.ticket_code).AsNoTracking().FirstOrDefaultAsync();
                        if (ticket.template_id == 17)
                        {
                            CareTask taskEdge = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "修刃",
                                memo = care.edge_degree == null ? "89" : care.edge_degree.ToString(),
                                sort = 20,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskEdge);
                            CareTask taskWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "热蜡",
                                memo = "",
                                sort = 40,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskWax);
                            CareTask taskSummer = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "寄存或快递",
                                memo = "",
                                sort = 50,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskSummer);
                            CareTask taskUnWax = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "刮蜡",
                                memo = "",
                                sort = 60,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskUnWax);
                            CareTask taskFinish = new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = "发板",
                                sort = 60,
                                create_date = DateTime.Now
                            };
                            await _db.careTask.AddAsync(taskFinish);
                            ticket.used = 1;
                            ticket.used_time = DateTime.Now;
                            _db.ticket.Entry(ticket).State = EntityState.Modified;
                            await _db.SaveChangesAsync();
                            _db.ticket.Entry(ticket).State = EntityState.Detached;
                            await _db.SaveChangesAsync();
                        }
                    }

                }
                else
                {
                    if (care.need_edge == 1)
                    {
                        CareTask taskEdge = new CareTask()
                        {
                            id = 0,
                            care_id = care.id,
                            task_name = "修刃",
                            memo = care.edge_degree == null ? "89" : care.edge_degree.ToString(),
                            sort = 20,
                            create_date = DateTime.Now
                        };
                        await _db.careTask.AddAsync(taskEdge);
                    }
                    if (care.need_repair == 1)
                    {
                        CareTask taskRepair = new CareTask()
                        {
                            id = 0,
                            care_id = care.id,
                            task_name = "维修",
                            memo = care.repair_memo,
                            sort = 30,
                            create_date = DateTime.Now
                        };
                        await _db.careTask.AddAsync(taskRepair);
                    }
                    if (care.free_wax == 1)
                    {
                        CareTask taskWax = new CareTask()
                        {
                            id = 0,
                            care_id = care.id,
                            task_name = "机打蜡",
                            memo = "",
                            sort = 40,
                            create_date = DateTime.Now
                        };
                        await _db.careTask.AddAsync(taskWax);
                    }
                    if (care.need_wax == 1)
                    {
                        CareTask taskWax = new CareTask()
                        {
                            id = 0,
                            care_id = care.id,
                            task_name = "热蜡",
                            memo = "",
                            sort = 40,
                            create_date = DateTime.Now
                        };
                        await _db.careTask.AddAsync(taskWax);
                    }
                    if (care.maintain_board == 1)
                    {
                        // 养板（与热蜡互斥，占热蜡的位置）：打蜡 → 刮蜡 交替做三轮蜡两轮刮，sort 40~44 依次排在刮蜡（50）之前。
                        // 末尾的「刮蜡」（need_unwax）是整个养板做完后的那一道，封板时没有
                        string[] steps = CareMaintainBoardSteps;
                        for (int s = 0; s < steps.Length; s++)
                        {
                            await _db.careTask.AddAsync(new CareTask()
                            {
                                id = 0,
                                care_id = care.id,
                                task_name = steps[s],
                                memo = "",
                                sort = 40 + s,
                                create_date = DateTime.Now
                            });
                        }
                    }
                    if (care.need_unwax == 1)
                    {
                        CareTask taskUnWax = new CareTask()
                        {
                            id = 0,
                            care_id = care.id,
                            task_name = "刮蜡",
                            memo = "",
                            sort = 50,
                            create_date = DateTime.Now
                        };
                        await _db.careTask.AddAsync(taskUnWax);
                    }
                    CareTask taskFinish = new CareTask()
                    {
                        id = 0,
                        care_id = care.id,
                        task_name = "发板",
                        sort = 60,
                        create_date = DateTime.Now
                    };
                    await _db.careTask.AddAsync(taskFinish);
                }
                if (care.ticket_code != null)
                {
                    Ticket ticket = await _db.ticket.Where(t => t.code == care.ticket_code).AsNoTracking().FirstOrDefaultAsync();
                    if (ticket != null)
                    {
                        ticket.used = 1;
                        ticket.used_time = DateTime.Now;
                        ticket.biz_type = "养护";
                        ticket.biz_id = care.id;
                        _db.ticket.Entry(ticket).State = EntityState.Modified;
                    }
                }
                // 学员卡核销（2026-10-30）：本单该 care 选了某某教练的学员卡 → 记一笔使用，归属到这位教练。
                // 幂等：coach_card_use 按 (养护, care.id, 0) 唯一，支付回调 / 重复调用 EffectCareOrder 只记一次。
                // 不再校验卡当前是否仍有效——定价（PlaceCareOrder）时已校验，付款后才被撤销的卡，这一单照常归属。
                if (care.coach_card_id != null)
                {
                    CoachCard? coachCard = await _db.coachCard.AsNoTracking().FirstOrDefaultAsync(c => c.id == care.coach_card_id && c.member_id != null);
                    if (coachCard != null)
                    {
                        // 开单时保存过报价就使用该笔订单当时的权益；部署前的老订单回退到领取快照。
                        var savedQuote = await _db.coachCardOrderQuote.AsNoTracking()
                            .FirstOrDefaultAsync(q => q.care_id == care.id && q.card_id == coachCard.id);
                        CoachCareQuote? coachQuote = savedQuote != null
                            ? new CoachCareQuote { cardId = coachCard.id, coachId = coachCard.coach_id,
                                mode = savedQuote.mode, value = savedQuote.mode_value,
                                baseAmount = savedQuote.base_amount, discount = savedQuote.discount_amount }
                            : await BuildCoachQuoteAsync(order.shop, care, coachCard, care.common_charge);
                        if (coachQuote != null && coachQuote.discount > 0)
                        {
                            CoachCardUse? coachUse = await new CoachPricingService(_db).NewUseAsync(coachCard, order.id, "养护", care.id, 0,
                                coachQuote.mode, coachQuote.value, coachQuote.baseAmount, Math.Min(coachQuote.discount, care.discount), DateTime.Now);
                            if (coachUse != null)
                            {
                                await _db.coachCardUse.AddAsync(coachUse);
                            }
                        }
                    }
                }
                // 次卡核销：本单该 care 用了会员卡 → 抵 1 次 + 写 punch_card_used。
                // 季卡（total==null）不扣次数、仍记录使用（供「上次使用时间」）。幂等：已有本 care 记录则跳过，
                // 防支付回调 / 重复调用 EffectCareOrder 重复扣。镜像 RentController.UseRentalPunchCard。
                if (care.use_card && care.card_id != null)
                {
                    await CareCardSaleService.LockAsync(_db, "punch-card:" + care.card_id);
                    bool alreadyUsed = await _db.punchCardUsed.AnyAsync(u => u.card_id == care.card_id
                        && u.order_id == order.id && u.biz_id == care.id && u.biz_type == "养护" && u.valid);
                    if (!alreadyUsed)
                    {
                        PunchCard punchCard = await _db.punchCard.AsTracking().Where(c => c.id == care.card_id).FirstOrDefaultAsync();
                        // 不再比对 punchCard.member_id == order.member_id：卡归属在 PlaceCareOrder 定价时
                        // 已按下单会员校验（不符会清 care.card_id），而 order.member_id 会在支付成功时被
                        // DealSuccessPaidOrder 改写为付款方（同人跨通道两个会员号即触发，实录 71884：
                        // 15506 下单选卡 → 支付宝付款方 41137 → 归属改写 → 旧守卫静默跳过核销）。
                        // 定价已享卡权益的单，生效时必须落 punch_card_used，否则计次卡白嫖、季卡丢使用记录。
                        // is_refund 例外：卡已退款（钱退回顾客）不得核销——PlaceCareOrder 定价时已清掉这类
                        // 卡引用，这里是防御（万一是先下单、后退卡的时序）
                        if (punchCard != null && !punchCard.is_refund && !punchCard.refund_pending)
                        {
                            if (punchCard.total != null && punchCard.remaining <= 0)
                                throw new InvalidOperationException("会员卡剩余次数不足");
                            PunchCardUsed cardUsed = new PunchCardUsed()
                            {
                                card_id = punchCard.id,
                                order_id = order.id,
                                biz_type = "养护",
                                biz_id = care.id,
                                payment_id = null,
                                punch_count = 1,
                                valid = true,
                                create_date = DateTime.Now
                            };
                            await _db.punchCardUsed.AddAsync(cardUsed);
                            if (punchCard.total != null)   // 非季卡才扣次数
                            {
                                punchCard.punches = (punchCard.punches ?? 0) + 1;
                                punchCard.update_date = DateTime.Now;
                                _db.punchCard.Entry(punchCard).State = EntityState.Modified;   // 全局 NoTracking，必须显式
                            }
                            // 季卡「开卡」：季卡是绑定装备的（equip_type/brand/scale 三项全非空即已限定装备），
                            // 但发卡/售卡时并不知道顾客拿哪块板来，三项是空的。第一次真正用它养护时，
                            // 就把这次养护的装备写进卡——此后这张季卡只能给这块板用。
                            // 只在三项**都为空**时写（已开卡的不覆盖），且本次装备信息要够全，
                            // 免得写进去一张残缺的绑定把卡废掉。
                            if (CareCardRules.RequiresEquipmentBinding(punchCard.total, punchCard.card_name)
                                && IsSeasonCardUnbound(punchCard) && HasFullEquipInfo(care))
                            {
                                punchCard.equip_type = (care.equipment ?? "").Trim();
                                punchCard.equip_brand = (care.brand ?? "").Trim();
                                punchCard.equip_scale = (care.scale ?? "").Trim();
                                punchCard.equip_serial = (care.serials ?? "").Trim();
                                punchCard.update_date = DateTime.Now;
                                _db.punchCard.Entry(punchCard).State = EntityState.Modified;
                                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog(
                                    "punch_card", "equip", punchCard.id, "季卡开卡绑定装备", null, order.staff_id,
                                    null, punchCard.equip_type + " " + punchCard.equip_brand + " " + punchCard.equip_scale,
                                    "首次使用该季卡养护，按本次装备开卡"));
                            }
                            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("care", "次卡消费",
                                care.id, "养护次卡消费", null, order.staff_id, "0", "1", "养护核销扣次卡"));
                        }
                    }
                }
            }
            if (newlyActivated)
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("food_voucher_care_payment", "ready",
                    order.id, "养护支付后餐券检查", order.member_id, order.staff_id, null, null, null));
            await _db.SaveChangesAsync();
        }
        [HttpGet("{careId}")]
        public async Task<ActionResult<ApiResult<Models.Order>?>> SetPickImageId(int careId, int imageId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Care care = await _db.care.Where(c => c.id == careId).FirstOrDefaultAsync();
            care.pick_image_id = imageId;
            _db.care.Entry(care).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            OrderController _orderHelper = new OrderController(_db, _config, _http);
            Models.Order order = await _orderHelper.GetOrder((int)care.order_id);
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order

            });
        }
        /// <summary>
        /// 修改修刃角度（用户 2026-11-25）：修刃开始之前都可以改；改了以后标签存根上印的角度就错了，
        /// 必须重新打印（MarkEdgeLabelPrinted），否则 SetTaskStatus 不让开始修刃。规则见 CareEdgeLabelRules。
        /// 第一次改时把改之前的角度记进 label_edge_degree（标签上印的），连改几次不变；改回标签上的角度就不用重打。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<Care?>>> SetEdgeDegree(int careId, string degree, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?> { code = 1, message = "没有权限", data = null });
            }
            if (!CareEdgeLabelRules.TryParseAngle(degree, out string newDegree, out string parseError))
            {
                return Ok(new ApiResult<Care?> { code = 1, message = parseError, data = null });
            }
            // 与「开始修刃」互斥：读到「修刃还没开始」到写入之间，不能让别人把它开始了
            await using var transaction = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            Care? care = await _db.care.Where(c => c.id == careId).AsTracking().FirstOrDefaultAsync();
            CareTask? edgeTask = await _db.careTask.AsNoTracking()
                .Where(t => t.care_id == careId && t.valid == 1 && t.task_name == CareEdgeLabelRules.EdgeTaskName)
                .OrderByDescending(t => t.id).FirstOrDefaultAsync();
            string? why = CareEdgeLabelRules.WhyCannotChange(care, edgeTask);
            if (why != null)
            {
                return Ok(new ApiResult<Care?> { code = 1, message = why, data = null });
            }
            string printed = CareEdgeLabelRules.PrintedDegree(care!.edge_degree);
            if (printed != newDegree)
            {
                string? prevDegree = care.edge_degree;
                care.label_edge_degree ??= printed;
                care.edge_degree = newDegree;
                care.update_date = DateTime.Now;
                await _db.coreDataModLog.AddAsync(Util.CreateCoreDataModLog("care", "edge_degree", care.id, prevDegree, newDegree,
                    null, staff.id, "养护订单详情页修改修刃角度"));
                await _db.SaveChangesAsync();
            }
            if (transaction != null) await transaction.CommitAsync();
            return Ok(new ApiResult<Care?> { code = 0, message = "", data = await GetCare(careId) });
        }

        /// <summary>
        /// 标签存根重新打印成功后调用：清掉「角度改过、标签没重打」的状态。degree 是这次打在标签上的角度，
        /// 和当前角度对不上（打印期间又被改了）就不算数，状态保留，要重新打。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<Care?>>> MarkEdgeLabelPrinted(int careId, string sessionKey,
            string sessionType = "wechat_mini_openid", string? degree = null)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?> { code = 1, message = "没有权限", data = null });
            }
            await using var transaction = _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            Care? care = await _db.care.Where(c => c.id == careId).AsTracking().FirstOrDefaultAsync();
            if (care == null || care.valid != 1)
            {
                return Ok(new ApiResult<Care?> { code = 1, message = "未找到养护装备", data = null });
            }
            if (CareEdgeLabelRules.IsPending(care.label_edge_degree, care.edge_degree))
            {
                string current = CareEdgeLabelRules.PrintedDegree(care.edge_degree);
                if (!string.IsNullOrWhiteSpace(degree) && degree.Trim() != current)
                {
                    return Ok(new ApiResult<Care?>
                    {
                        code = 1,
                        message = "打印的标签角度（" + degree.Trim() + "°）和当前修刃角度（" + current + "°）不一致，请重新打印",
                        data = null
                    });
                }
                string? prevLabel = care.label_edge_degree;
                care.label_edge_degree = null;
                care.update_date = DateTime.Now;
                await _db.coreDataModLog.AddAsync(Util.CreateCoreDataModLog("care", "label_edge_degree", care.id, prevLabel, null,
                    null, staff.id, "重新打印标签存根"));
                await _db.SaveChangesAsync();
            }
            if (transaction != null) await transaction.CommitAsync();
            return Ok(new ApiResult<Care?> { code = 0, message = "", data = await GetCare(careId) });
        }

        /// <summary>
        /// 修刃角度的修改历史（用户 2026-11-25）：这件装备角度改过几次、谁什么时候从几度改成几度、重新打印过几次标签存根，新的在前。
        /// 职级 >= 100 的员工可看。记录来自审计日志，规则见 CareEdgeHistoryRules。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<CareEdgeHistoryItem>?>>> GetEdgeHistory(int careId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<List<CareEdgeHistoryItem>?>> Fail(string message)
                => Ok(new ApiResult<List<CareEdgeHistoryItem>?> { code = 1, message = message, data = null });
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Fail("没有权限");
            }
            var care = await _db.care.AsNoTracking().Where(c => c.id == careId).Select(c => new { c.edge_degree }).FirstOrDefaultAsync();
            if (care == null)
            {
                return Fail("未找到养护装备");
            }
            // 写日志的两处 table_name 大小写不同（care / Care）；库里不区分大小写，这里都查出来，规则里再按忽略大小写过滤
            List<CoreDataModLog> logs = await _db.coreDataModLog.AsNoTracking().Include(l => l.staff)
                .Where(l => l.key_value == careId && (l.table_name == "care" || l.table_name == "Care")
                    && (l.field_name == CareEdgeHistoryRules.FIELD_ANGLE || l.field_name == CareEdgeHistoryRules.FIELD_LABEL))
                .ToListAsync();
            return Ok(new ApiResult<List<CareEdgeHistoryItem>?> { code = 0, message = "", data = CareEdgeHistoryRules.Build(care.edge_degree, logs) });
        }

        /// <summary>
        /// 养护装备单项备注（care.memo）的修改历史（新的在前，来自审计日志 core_data_mod_log）。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<CareMemoHistoryItem>?>>> GetCareMemoHistory(int careId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<List<CareMemoHistoryItem>?>> Fail(string message)
                => Ok(new ApiResult<List<CareMemoHistoryItem>?> { code = 1, message = message, data = null });
            Staff? staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null)
            {
                return Fail("没有权限");
            }
            bool exists = await _db.care.AsNoTracking().AnyAsync(c => c.id == careId);
            if (!exists)
            {
                return Fail("未找到养护装备");
            }
            List<CoreDataModLog> logs = await _db.coreDataModLog.AsNoTracking().Include(l => l.staff)
                .Where(l => l.key_value == careId
                    && (l.table_name == "Care" || l.table_name == "care")
                    && l.field_name == "memo")
                .ToListAsync();
            return Ok(new ApiResult<List<CareMemoHistoryItem>?> { code = 0, message = "", data = CareMemoHistoryRules.Build("care", logs) });
        }

        /// <summary>
        /// 养护订单备注（order.memo）的修改历史（新的在前，来自审计日志 core_data_mod_log）。
        /// </summary>
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<CareMemoHistoryItem>?>>> GetOrderMemoHistory(int orderId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<List<CareMemoHistoryItem>?>> Fail(string message)
                => Ok(new ApiResult<List<CareMemoHistoryItem>?> { code = 1, message = message, data = null });
            Staff? staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null)
            {
                return Fail("没有权限");
            }
            bool exists = await _db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1);
            if (!exists)
            {
                return Fail("未找到订单");
            }
            List<CoreDataModLog> logs = await _db.coreDataModLog.AsNoTracking().Include(l => l.staff)
                .Where(l => l.key_value == orderId
                    && (l.table_name == "Order" || l.table_name == "order")
                    && l.field_name == "memo")
                .ToListAsync();
            return Ok(new ApiResult<List<CareMemoHistoryItem>?> { code = 0, message = "", data = CareMemoHistoryRules.Build("order", logs) });
        }

        [HttpGet("{taskId}")]
        public async Task<ActionResult<ApiResult<Care?>>> SetTaskStatus(int taskId, string status,
            string scene, string sessionKey, string sessionType = "wechat_mini_openid",
            string? dealMethod = null, string? storeMemo = null, string? taskMemo = null,
            bool isCancel = false, string? cancelReason = null)
        {
            scene = Util.UrlDecode(scene);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            var taskOrderId = await (from t in _db.careTask join c in _db.care on t.care_id equals c.id
                where t.id == taskId && t.valid == 1 select c.order_id).FirstOrDefaultAsync();
            var internalCareId = await (from t in _db.careTask join c in _db.care on t.care_id equals c.id
                where t.id == taskId && t.valid == 1 && c.biz_type == InternalCareRules.OrderType select (int?)c.id).FirstOrDefaultAsync();
            await using var cancelTransaction = (isCancel || internalCareId != null || taskOrderId != null) && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            CareTask? careTask = null;
            try
            {
                if (taskOrderId != null) await CareCardSaleService.LockAsync(_db, "care-card-order:" + taskOrderId);
                if (internalCareId != null)
                {
                    await CareCardSaleService.LockAsync(_db, "internal-care-task:" + internalCareId);
                    if (await _db.care.AsNoTracking().AnyAsync(c => c.id == internalCareId && c.is_cancel))
                        return Ok(new ApiResult<Care?> { code = 1, message = "养护已取消，不能操作任务", data = null });
                }
                careTask = await _db.careTask.Where(t => t.id == taskId && t.valid == 1).AsTracking().FirstOrDefaultAsync();
                if (careTask == null) return Ok(new ApiResult<Care?> { code = 1, message = "未找到养护任务", data = null });
                if (taskOrderId != null && (careTask.task_name ?? "").Trim() != "安全检查"
                    && await _db.cardOrderRefundBatch.AsNoTracking().AnyAsync(b => b.order_id == taskOrderId && b.status == "processing"))
                {
                    var history = await (from t in _db.careTask.AsNoTracking() join c in _db.care.AsNoTracking() on t.care_id equals c.id
                        where c.order_id == taskOrderId && c.valid == 1 select t).ToListAsync();
                    if (CareRefundClosureService.HasOnlySafetyWork(history))
                        return Ok(new ApiResult<Care?> { code = 1, message = "退款处理中，请等待退款结果后再操作", data = null });
                }

                if (taskOrderId != null)
                {
                    string? unpaid = await CareProxyDepositService.TaskBlockedMessageAsync(_db, taskOrderId.Value, careTask, status,
                        dealMethod == null ? null : Util.UrlDecode(dealMethod), isCancel);
                    if (unpaid != null) return Ok(new ApiResult<Care?> { code = 1, message = unpaid, data = null });
                }

                // 改过修刃角度、标签还没重新打印：不能开始修刃（标签上印的角度是错的）。只拦「开始」，已开始的照常结束。
                if (status == "已开始" && careTask.task_name == CareEdgeLabelRules.EdgeTaskName)
                {
                    Care? edgeCare = await _db.care.AsNoTracking().FirstOrDefaultAsync(c => c.id == careTask.care_id);
                    string? blocked = CareEdgeLabelRules.StartBlockedMessage(edgeCare);
                    if (blocked != null) return Ok(new ApiResult<Care?> { code = 1, message = blocked, data = null });
                }

                Care? careCancel = null;
                if (isCancel && status == "已完成" && careTask.task_name == "发板")
                {
                    careCancel = await _db.care.Where(c => c.id == careTask.care_id).AsTracking().FirstOrDefaultAsync();
                    // 券可能已退回后再次核销；必须先看养护取消标记，不能只依赖券当前的 used 值。
                    if (careCancel?.is_cancel == true)
                        return Ok(new ApiResult<Care> { code = 0, message = "", data = await GetCare(careTask.care_id) });
                }

                if (status == "已开始" && careTask.status == "强行中止"
                    && await _db.care.AnyAsync(c => c.id == careTask.care_id && c.biz_type == InternalCareRules.OrderType))
                {
                    careTask.end_time = null;
                    careTask.terminate_staff_id = null;
                }
                CoreDataModLog log = Util.CreateCoreDataModLog("care_task", "status", taskId, careTask.status, status, null, staff.id, scene);
                careTask.status = status;
                switch (status)
                {
                    case "已开始":
                        careTask.start_time = DateTime.Now;
                        careTask.staff_id = staff.id;
                        break;
                    case "已完成":
                        careTask.end_time = DateTime.Now;
                        careTask.staff_id = staff.id;
                        if (careTask.task_name == "发板")
                        {
                            if (isCancel)
                            {
                                // 取消：装备未真正完成养护，跳过"养护完成赠送"券，改记 Care.is_cancel/cancel_reason
                                if (careCancel != null)
                                {
                                    await CareCardSaleService.ReverseCareUseAsync(_db, careCancel, staff.id,
                                        cancelReason == null ? "" : Util.UrlDecode(cancelReason));
                                    await ReverseCareTicketsAsync(_db, careCancel, staff.id, scene,
                                        cancelReason == null ? "" : Util.UrlDecode(cancelReason));
                                    // 学员卡：卡可重复使用，取消只是把这一件的使用记录置为已反向，不影响卡本身
                                    await new CoachPricingService(_db).ReverseUseAsync("养护", careCancel.id, 0,
                                        "取消养护：" + (cancelReason == null ? "" : Util.UrlDecode(cancelReason)), DateTime.Now);
                                    careCancel.is_cancel = true;
                                    careCancel.cancel_reason = cancelReason != null ? Util.UrlDecode(cancelReason) : null;
                                    careCancel.update_date = DateTime.Now;
                                    _db.care.Entry(careCancel).State = EntityState.Modified;
                                    CoreDataModLog cancelLog = CoreDataModLog.CreateManualLog("care", "is_cancel", careCancel.id,
                                        scene, null, staff.id, "0", "1",
                                        "取消发板" + (string.IsNullOrEmpty(careCancel.cancel_reason) ? "" : "，原因：" + careCancel.cancel_reason));
                                    await _db.coreDataModLog.AddAsync(cancelLog);
                                }
                            }
                            else
                            {
                                bool refundReturn = taskOrderId != null && await CareRefundClosureService.IsRefundClosedAsync(_db, taskOrderId.Value);
                                if (!refundReturn)
                                {
                                    try
                                    {
                                        TicketController _tHelper = new TicketController(_db, _config);
                                        Care careFinish = await _db.care.Where(c => c.id == careTask.care_id).AsNoTracking().FirstOrDefaultAsync();
                                        Models.Order order = await _db.order.Where(o => o.id == careFinish.order_id).AsNoTracking().FirstOrDefaultAsync();
                                        await _tHelper.CreateTicket(16, order.member_id, staff.id, "养护完成赠送", "养护", careFinish.id, true, DateTime.Now, null);
                                    }
                                    catch
                                    {
                                    }
                                    // 封板的装备：取板后再给顾客发一张开板刮蜡券。
                                    await GrantSealBoardTicketAsync(careTask.care_id, staff.id);
                                }
                            }
                        }
                        break;
                    case "强行中止":
                        careTask.end_time = DateTime.Now;
                        careTask.terminate_staff_id = staff.id;
                        break;
                    default:
                        break;
                }
                // taskMemo 显式传入（哪怕空串）时代表调用方要写真实备注，覆盖默认的 "memo=场景字符串" 行为；
                // 不传（null）时保持旧语义不变——memo 记录本次状态变更的场景，供审计追溯
                careTask.memo = taskMemo != null ? Util.UrlDecode(taskMemo) : scene;
                careTask.update_date = DateTime.Now;
                careTask.deal_method = dealMethod != null? Util.UrlDecode(dealMethod):null;
                careTask.store_memo = storeMemo != null ? Util.UrlDecode(storeMemo): null;
                await _db.coreDataModLog.AddAsync(log);
                _db.careTask.Entry(careTask).State = EntityState.Modified;
                await _db.SaveChangesAsync();

                if (cancelTransaction != null) await cancelTransaction.CommitAsync();
            }
            catch
            {
                if (cancelTransaction != null)
                {
                    await cancelTransaction.RollbackAsync();
                    // 调用方可能继续保存错误日志，不能把已回滚的退券、返次和取消状态重新写入。
                    _db.ChangeTracker.Clear();
                }
                throw;
            }
            Care care = await GetCare(careTask.care_id);
            if (care != null && care.order_id != null && status == "已完成" && careTask.task_name == "发板" && !isCancel)
            {
                var voucherService = new FoodVoucherService(_db, _config, _http);
                care.foodVoucher = await voucherService.GetOrderFoodVoucherAsync(care.order_id.Value);
                care.grantedCoupons = await voucherService.GetOrderGrantedCouponsAsync(
                    care.order_id.Value, new[] { care.id }, new[] { care.ticket_code ?? "" });
            }
            //非雪季养护打蜡完成，下一步应该是快递和寄存步骤的开始
            if (care.biz_type == "非雪季养护" && careTask.task_name == "热蜡" && careTask.status == "已完成")
            {
                CareTask nextTask = care.tasks.OrderBy(t => t.sort).Where(t => t.sort > careTask.sort).FirstOrDefault();
                if (nextTask != null && (nextTask.task_name.IndexOf("存") >= 0 || nextTask.task_name.IndexOf("快递") >= 0))
                {
                    nextTask.status = "已开始";
                    nextTask.start_time = DateTime.Now;
                    nextTask.staff_id = staff.id;

                    _db.careTask.Entry(nextTask).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }
            return Ok(new ApiResult<Care>()
            {
                code = 0,
                message = "",
                data = care
            });
        }
        // 封板的装备取板（发板完成）后，给顾客发一张开板刮蜡券（模板 CareSealRules.SealTicketTemplateId）。
        // 同一件装备只发一次：发板重复提交（重试、验证码重放）不会多发；发券失败只记日志，不能拖垮取板本身。
        private async Task GrantSealBoardTicketAsync(int careId, int staffId)
        {
            try
            {
                Care care = await _db.care.Where(c => c.id == careId).AsNoTracking().FirstOrDefaultAsync();
                if (!CareSealRules.ShouldGrantTicket(care) || care.order_id == null)
                {
                    return;
                }
                int? memberId = await _db.order.Where(o => o.id == care.order_id).Select(o => o.member_id).FirstOrDefaultAsync();
                if (memberId == null)
                {
                    return;
                }
                string memo = CareSealRules.GrantMemo(careId);
                bool granted = await _db.ticket.AnyAsync(t => t.template_id == CareSealRules.SealTicketTemplateId
                    && t.create_memo == memo);
                if (granted)
                {
                    return;
                }
                TicketController ticketHelper = new TicketController(_db, _config);
                await ticketHelper.CreateTicket(CareSealRules.SealTicketTemplateId, memberId, staffId, memo,
                    "养护", careId, true, DateTime.Now, null);
            }
            catch (Exception ex)
            {
                Console.WriteLine("封板取板发开板刮蜡券失败 care=" + careId + "：" + ex);
            }
        }
        internal static async Task ReverseCareTicketsAsync(ApplicationDBContext db, Care care, int? staffId, string scene, string reason)
        {
            int? generatedTemplate = care.biz_type == "非雪季养护" && care.order_id != null
                ? care.summer switch { "now" => 17, "later" => 18, _ => (int?)null }
                : null;
            string? selectedCode = string.IsNullOrWhiteSpace(care.ticket_code) ? null : care.ticket_code;
            var tickets = await db.ticket.AsTracking().Where(t => t.used == 1 && t.biz_type == "养护" && t.biz_id == care.id
                && ((selectedCode != null && t.code == selectedCode)
                    || (generatedTemplate != null && t.template_id == generatedTemplate && t.order_id == care.order_id)))
                .ToListAsync();
            foreach (var ticket in tickets)
            {
                string previousUse = ticket.used_time?.ToString("yyyy-MM-dd HH:mm:ss") ?? "未记录";
                ticket.used = 0;
                ticket.used_time = null;
                db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("ticket", "used", 0, scene, ticket.member_id, staffId,
                    "1", "0", $"取消养护退券；code={ticket.code}；order={care.order_id}；care={care.id}；原使用时间={previousUse}；原因={reason}"));
            }
        }

        [HttpGet("{careId}")]
        public async Task<ActionResult<ApiResult<Care?>>> CreateVerifyCode(int careId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            string code = new Random().Next(0, 9999).ToString().PadLeft(4, '0');
            Care care = await _db.care.Where(c => c.id == careId).FirstOrDefaultAsync();
            Models.Order order = await _db.order.Where(o => o.id == care.order_id).FirstOrDefaultAsync();
            care.veri_code = code;
            care.veri_code_time = DateTime.Now;
            care.update_date = DateTime.Now;
            _db.care.Add(care).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            string content = order.code + "|品牌：" + care.equipment + care.brand + "长度：" + care.scale + "|" + code;
            try
            {
                string notUrl = "https://wxoa.snowmeet.top/api/TemlateMessage/SendTemplateMessage?memberId=" + order.member_id.ToString()
                    + "&templateId=" + Util.UrlEncode("-FxfVcWYFq079YIWfaT6khxQn6__b-CD9Xty_M_iP1U") + "&first=" + Util.UrlEncode("") + "&keywords=" + Util.UrlEncode(content)
                    + "&remark=" + Util.UrlDecode("") + "&url=" + Util.UrlEncode("") + "&sessionKey=" + Util.UrlEncode("abcd123!@#");
                Util.GetWebContent(notUrl);
            }
            catch
            {

            }
            return Ok(new ApiResult<Care?>()
            {
                code = 0,
                message = "",
                data = care
            });
        }
        [HttpGet("{careId}")]
        public async Task<ActionResult<ApiResult<Care?>>> VeriCareFinishCode(int careId,
            string code, string sessionKey, string sessionType = "wechat_mini_openid",
            bool isCancel = false, string? cancelReason = null)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff.title_level < 100)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Care care = await _db.care.Where(c => c.id == careId).Include(c => c.tasks).AsNoTracking().FirstOrDefaultAsync();
            if (care.veri_code != code || care.veri_code_time == null || ((DateTime)care.veri_code_time).AddMinutes(60) < DateTime.Now)
            {
                return Ok(new ApiResult<Care?>()
                {
                    code = 1,
                    message = "验证码错误或已过期",
                    data = null
                });
            }
            CareTask finishTask = care.tasks.Where(t => t.task_name == "发板" && t.valid == 1).FirstOrDefault();
            var finishResult = await SetTaskStatus(finishTask.id, "已完成", "验证码", sessionKey, sessionType,
                null, null, null, isCancel, cancelReason);
            if (finishResult.Result is OkObjectResult { Value: ApiResult<Care?> result } && result.code != 0)
                return finishResult;
            care = await _db.care.Where(c => c.id == careId).Include(c => c.tasks.Where(t => t.valid == 1)).AsNoTracking().FirstOrDefaultAsync();
            if (care != null && care.order_id != null && !isCancel)
            {
                var voucherService = new FoodVoucherService(_db, _config, _http);
                care.foodVoucher = await voucherService.GetOrderFoodVoucherAsync(care.order_id.Value);
                care.grantedCoupons = await voucherService.GetOrderGrantedCouponsAsync(
                    care.order_id.Value, new[] { care.id }, new[] { care.ticket_code ?? "" });
            }
            return Ok(new ApiResult<Care?>()
            {
                code = 0,
                message = "",
                data = care
            });
        }
        /*
        [NonAction]
        public async Task<Care> GetCare(int careId)
        {
            Care care = await _db.care.Where(c => c.id == careId)
                .Include(c => c.tasks).ThenInclude(t => t.staff)
                .AsNoTracking().FirstOrDefaultAsync();
            return care;
        }
        */
        [HttpGet]
        public async Task<ActionResult<List<CareReport>>> GetReport(DateTime startDate, DateTime endDate,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<CareReport>>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            List<Care> cares = await _db.care
                .Include(c => c.order).ThenInclude(o => o.member).ThenInclude(m => m.memberSocialAccounts.Where(m => m.valid == 1))
                .Include(c => c.order).ThenInclude(o => o.payments).ThenInclude(p => p.refunds)
                .Include(c => c.order).ThenInclude(o => o.staff)
                .Include(c => c.tasks.Where(t => t.valid == 1)).ThenInclude(t => t.staff)
                .Where(c => c.order.biz_date.Date >= startDate.Date && c.order.biz_date.Date <= endDate.Date
                && c.valid == 1 && c.order.valid == 1 && c.order.is_test == 0)
                .OrderByDescending(c => c.order.id).AsSplitQuery().AsNoTracking().ToListAsync();
            List<CareReport> reports = new List<CareReport>();
            for (int i = 0; i < cares.Count; i++)
            {
                Care care = cares[i];
                CareTask taskEdge = care.tasks.Where(t => t.task_name == "修刃" && t.valid == 1).FirstOrDefault();
                CareTask taskWax = care.tasks.Where(t => (t.task_name == "打蜡" || t.task_name == "热蜡" || t.task_name == CareMaintainBoardSteps[0]) && t.valid == 1).FirstOrDefault();
                CareTask taskUnWax = care.tasks.Where(t => t.task_name == "刮蜡" && t.valid == 1).FirstOrDefault();
                CareTask taskRepair = care.tasks.Where(t => t.task_name == "维修" && t.valid == 1).FirstOrDefault();
                CareTask taskSafe = care.tasks.Where(t => t.task_name == "安全检查" && t.valid == 1).FirstOrDefault();
                CareTask taskGiveOut = care.tasks.Where(t => t.task_name == "发板" && t.valid == 1).FirstOrDefault();
                Staff staffEdge = taskEdge != null ? taskEdge.staff : null;
                Staff staffWax = taskWax != null ? taskWax.staff : null;
                Staff staffUnWax = taskUnWax != null ? taskUnWax.staff : null;
                Staff staffRepair = taskRepair != null ? taskRepair.staff : null;
                Staff staffSafe = taskSafe != null ? taskSafe.staff : null;
                Staff staffGiveOut = taskGiveOut != null ? taskGiveOut.staff : null;

                CareReport report = new CareReport()
                {
                    id = care.id,
                    order_id = care.order.code,
                    order = care.order,
                    shop = care.order.shop,
                    total_paid = care.order.paidAmount,
                    task_flow_num = care.task_flow_code,
                    equip_type = care.equipment,
                    equip_brand = care.brand,
                    equip_scale = care.scale,
                    degree = care.edge_degree != null ? care.edge_degree.ToString() : "",
                    edge = staffEdge != null ? staffEdge.name : "",
                    wax = staffWax != null ? staffWax.name : "",
                    unwax = staffUnWax != null ? staffUnWax.name : "",
                    more = care.repair_memo == null ? "" : care.repair_memo,
                    memo = care.memo,
                    jishi = staffRepair != null ? staffRepair.name : "",
                    additional_fee = care.repair_charge,
                    staff = care.order.staff.name,
                    logs = care.tasks
                };
                reports.Add(report);
            }
            return Ok(reports);
            /*
            return Ok(new ApiResult<List<CareReport>>()
            {
                code = 0,
                message = "",
                data = reports
            });
            /*
            List<CareReport> reports = await _db.careReport.Where(c => c.create_date >= startDate && c.create_date <= endDate).ToListAsync();
            return Ok(new ApiResult<List<CareReport>>()
            {
                code = 0,
                message = "",
                data = reports
            });
            */
        }
        // 会员名下装备列表（按装备类型）：优先从 member_equipment 读取；若该会员尚未建立装备档案（如旧测试直接写 care 表）则回退按历史有效 care 聚合。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMemberCaredEquipments([FromQuery] int memberId,
            [FromQuery] string equipment, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            equipment = Util.UrlDecode(equipment).Trim();
            if (await _db.memberEquipment.AsNoTracking().AnyAsync(e => e.member_id == memberId && e.valid == 1 && e.is_merge == 0 && e.merge_id == null))
            {
                // 旧版小程序只调本接口（新版调 MemberEquipment/ListByStaff）：过滤无品牌项并兜底日期，保证旧版弹窗展示不留空
                List<MemberEquipmentView> managedList = (await new MemberEquipmentService(_db, _config).ListAsync(memberId, equipment))
                    .Where(v => !string.IsNullOrWhiteSpace(v.brand))
                    .Select(v => { v.last_care_date ??= v.create_date; return v; })
                    .ToList();
                return Ok(new ApiResult<object>() { code = 0, message = "", data = managedList });
            }
            List<Care> cares = await _db.care
                .Where(c => c.valid == 1 && c.equipment != null && c.equipment.Trim() == equipment
                    && c.order.member_id == memberId
                    && (c.brand_id != null || c.brand != null && c.brand.Trim() != ""))
                .OrderByDescending(c => c.create_date)
                .Include(c => c.careImages).ThenInclude(i => i.image)
                .AsNoTracking().ToListAsync();
            List<object> list = new List<object>();
            HashSet<string> seen = new HashSet<string>();
            Dictionary<string, (string Thumbnail, string Original)> photoByEquipment = new();
            foreach (Care historyCare in cares)
            {
                string historyKey = (historyCare.brand ?? "").Trim() + "|" + (historyCare.scale ?? "").Trim();
                if (photoByEquipment.ContainsKey(historyKey))
                {
                    continue;
                }
                var photo = historyCare.careImages
                    .Where(i => i.valid && i.image != null
                        && !string.IsNullOrWhiteSpace(i.image.thumbUrl)
                        && !string.IsNullOrWhiteSpace(i.image.file_path_name))
                    .OrderBy(i => i.id)
                    .Select(i => new { Thumbnail = i.image.thumbUrl, Original = i.image.file_path_name })
                    .FirstOrDefault();
                if (photo != null)
                {
                    photoByEquipment[historyKey] = (photo.Thumbnail, photo.Original);
                }
            }
            foreach (Care c in cares)
            {
                string key = (c.brand ?? "").Trim() + "|" + (c.scale ?? "").Trim();
                if (seen.Contains(key))
                {
                    continue;
                }
                seen.Add(key);
                photoByEquipment.TryGetValue(key, out var photo);
                list.Add(new
                {
                    brand = c.brand,
                    scale = c.scale,
                    boot_length = c.boot_length,
                    serials = c.serials,
                    year = c.year,
                    with_pole = c.with_pole,
                    last_care_date = c.create_date,
                    photoUrl = photo.Thumbnail,
                    photoFullUrl = photo.Original
                });
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = list });
        }

        public class PagedCareItemResult
        {
            public List<Care> items { get; set; } = new();
            public int total { get; set; } = 0;
        }

        public class CareProgressItem
        {
            public int id { get; set; }
            public int order_id { get; set; }
            public string order_code { get; set; } = "";
            public string shop { get; set; } = "";
            public string? biz_type { get; set; }
            public string equipment { get; set; } = "";
            public string? brand { get; set; }
            public string? scale { get; set; }
            public DateTime create_date { get; set; }
            public string? customerName { get; set; }
            public string? customerCell { get; set; }
            public int completedCount { get; set; }
            public int pendingCount { get; set; }
            public List<string> completedTasks { get; set; } = new();
            public List<string> pendingTasks { get; set; } = new();
            public List<string> thumbUrls { get; set; } = new();
        }

        public class CarePendingTaskStat
        {
            public string taskName { get; set; } = "";
            public int count { get; set; } = 0;
        }

        public class PagedCareProgressItemResult
        {
            public List<CareProgressItem> items { get; set; } = new();
            public int total { get; set; } = 0;
            public List<CarePendingTaskStat> taskStats { get; set; } = new();
        }

        // 养护已生效订单里所有"未发板"的装备（顾客已送来养护、还没取走）。一件装备一条，供店员
        // 催取用。"已生效"= task_flow_code!=null（EffectCareOrder 跑过）；"未发板"= 该 care 任务链里
        // task_name=="发板" 那条的 status 不是 已完成/强行中止（is_cancel=true 时发板任务本身已是
        // "已完成"，天然被这条判定排除，无需额外处理）。分页与 Order/GetOrdersByStaffPaged 同款：
        // 先按条件查出全量再内存 Skip/Take（这个"店里正压着的未取件装备"工作集本身有界，不算大列表）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<PagedCareItemResult>>> GetUnpickedCareItemsByStaff(
            string? shop, string? equipment, string? brand, string? cell,
            string sessionKey, string sessionType = "wechat_mini_openid",
            bool? isTest = null, bool? isSummerCare = null, string sortOrder = "asc",
            int pageIndex = 1, int pageSize = 10)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = shop == null ? null : Util.UrlDecode(shop);
            // shop 可以是逗号分隔的多个店名（联合查询）；单个店名或不带时和以前一样
            var (allShops, shopList) = SnowmeetApi.Helpers.ShopFilter.ForQuery(shop);
            equipment = equipment == null ? null : Util.UrlDecode(equipment);
            brand = brand == null ? null : Util.UrlDecode(brand);
            cell = cell == null ? null : Util.UrlDecode(cell);

            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<PagedCareItemResult>() { code = 1, message = "不是管理员", data = null });
            }

            // 库里有编号的记录不再存品牌文字：先把搜索词换成品牌编号。
            // 查询里用 EF.Constant 把编号直接写进语句：当一个参数传的话，读任务的拆分子查询要多读近一倍数据
            List<int> brandIds = brand == null ? new() : (await BrandCatalog.LoadAsync(_db)).SearchIds(brand);
            List<Care> candidates = await _db.care
                .Where(c => c.valid == 1 && c.task_flow_code != null
                    && c.order.valid == 1 && c.order.type == "养护"
                    && (allShops || shopList.Contains(c.order.shop.Trim()))
                    && (equipment == null || c.equipment.Trim().Equals(equipment.Trim()))
                    && (brand == null
                        || (c.brand_id != null && EF.Constant(brandIds).Contains(c.brand_id.Value))
                        || (c.brand_id == null && c.brand != null && c.brand.Contains(brand)))
                    && (cell == null ||
                        (c.order.contact_num != null && c.order.contact_num.Contains(cell)) ||
                        (c.order.member != null && c.order.member.memberSocialAccounts.Any(msa =>
                            msa.type.Trim().Equals("cell") && msa.num.Contains(cell))))
                    && (isTest == null || c.order.is_test == ((bool)isTest ? 1 : 0))
                    && (isSummerCare == null || (c.biz_type == "非雪季养护") == isSummerCare)
                )
                .Include(c => c.tasks.Where(t => t.valid == 1))
                .Include(c => c.careImages).ThenInclude(i => i.image)
                .Include(c => c.order).ThenInclude(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                .AsSplitQuery().AsNoTracking()
                .ToListAsync();

            IEnumerable<Care> filtered = candidates.Where(c =>
            {
                List<CareTask> validTasks = c.tasks?.Where(t => t.valid == 1).OrderBy(t => t.sort).ThenBy(t => t.create_date).ToList() ?? new();
                CareTask finishTask = validTasks.Where(t => t.task_name == "发板").FirstOrDefault();
                if (finishTask == null || finishTask.status == "已完成" || finishTask.status == "强行中止")
                {
                    return false;
                }

                bool hasPendingNonGiveOut = validTasks.Any(t => t.task_name != "发板" && t.status != "已完成" && t.status != "强行中止");
                return !hasPendingNonGiveOut;
            });
            List<Care> unpicked = (sortOrder != null && sortOrder.Trim().ToLower() == "desc"
                    ? filtered.OrderByDescending(c => c.create_date)
                    : filtered.OrderBy(c => c.create_date))
                .ToList();

            int total = unpicked.Count;
            List<Care> paged = unpicked.Skip((pageIndex - 1) * pageSize).Take(pageSize).ToList();
            await CareEquipmentMergeService.ApplyAsync(_db, paged);

            return Ok(new ApiResult<PagedCareItemResult>()
            {
                code = 0,
                message = "",
                data = new PagedCareItemResult { items = paged, total = total }
            });
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<PagedCareProgressItemResult>>> GetIncompleteCareItemsByStaff(
            string? shop, string? equipment, string? brand, string? cell,
            string sessionKey, string sessionType = "wechat_mini_openid",
            bool? isTest = null, bool? isSummerCare = null, string sortOrder = "asc",
            DateTime? startDate = null, DateTime? endDate = null,
            int pageIndex = 1, int pageSize = 10)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = shop == null ? null : Util.UrlDecode(shop);
            // shop 可以是逗号分隔的多个店名（联合查询）；单个店名或不带时和以前一样
            var (allShops, shopList) = SnowmeetApi.Helpers.ShopFilter.ForQuery(shop);
            equipment = equipment == null ? null : Util.UrlDecode(equipment);
            brand = brand == null ? null : Util.UrlDecode(brand);
            cell = cell == null ? null : Util.UrlDecode(cell);

            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null)
            {
                return Ok(new ApiResult<PagedCareProgressItemResult>() { code = 1, message = "不是管理员", data = null });
            }

            // 库里有编号的记录不再存品牌文字：先把搜索词换成品牌编号。
            // 查询里用 EF.Constant 把编号直接写进语句：当一个参数传的话，读任务的拆分子查询要多读近一倍数据
            List<int> brandIds = brand == null ? new() : (await BrandCatalog.LoadAsync(_db)).SearchIds(brand);
            List<Care> candidates = await _db.care
                .Where(c => c.valid == 1 && c.task_flow_code != null && c.is_cancel != true
                    && c.order.valid == 1 && c.order.type == "养护"
                    && (allShops || shopList.Contains(c.order.shop.Trim()))
                    && (equipment == null || c.equipment != null && c.equipment.Trim().Equals(equipment.Trim()))
                    && (brand == null
                        || (c.brand_id != null && EF.Constant(brandIds).Contains(c.brand_id.Value))
                        || (c.brand_id == null && c.brand != null && c.brand.Contains(brand)))
                    && (startDate == null || c.create_date.Date >= ((DateTime)startDate).Date)
                    && (endDate == null || c.create_date.Date <= ((DateTime)endDate).Date)
                    && (cell == null ||
                        (c.order.contact_num != null && c.order.contact_num.Contains(cell)) ||
                        (c.order.member != null && c.order.member.memberSocialAccounts.Any(msa =>
                            msa.type.Trim().Equals("cell") && msa.num.Contains(cell))))
                    && (isTest == null || c.order.is_test == ((bool)isTest ? 1 : 0))
                    && (isSummerCare == null || (c.biz_type == "非雪季养护") == isSummerCare)
                )
                .Include(c => c.tasks.Where(t => t.valid == 1))
                .Include(c => c.careImages).ThenInclude(i => i.image)
                .Include(c => c.order).ThenInclude(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                .AsSplitQuery().AsNoTracking()
                .ToListAsync();

            await CareEquipmentMergeService.ApplyAsync(_db, candidates);

            List<CareProgressItem> progressItems = new();
            foreach (Care care in candidates)
            {
                List<CareTask> validTasks = care.tasks?.Where(t => t.valid == 1).OrderBy(t => t.sort).ThenBy(t => t.create_date).ToList() ?? new();
                // "养护项目"只统计真实工序，排除发板终态任务（它不是养护加工项目本身）。
                List<CareTask> serviceTasks = validTasks.Where(t => t.task_name != null && t.task_name.Trim() != "发板").ToList();
                List<string> completedTasks = serviceTasks.Where(t => t.status == "已完成")
                    .Select(t => t.task_name?.Trim() ?? "")
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();
                List<string> pendingTasks = serviceTasks.Where(t => t.status != "已完成" && t.status != "强行中止")
                    .Select(t => t.task_name?.Trim() ?? "")
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToList();
                if (pendingTasks.Count == 0)
                {
                    continue;
                }

                progressItems.Add(new CareProgressItem
                {
                    id = care.id,
                    order_id = care.order_id ?? 0,
                    order_code = care.order?.code ?? "",
                    shop = care.order?.shop ?? "",
                    biz_type = care.biz_type,
                    equipment = care.equipment ?? "",
                    brand = care.brand,
                    scale = care.scale,
                    create_date = care.create_date,
                    customerName = care.order?.customerCalledName ?? care.order?.member?.real_name,
                    customerCell = care.order?.contact_num ?? (care.order?.member?.memberSocialAccounts?.FirstOrDefault(msa => msa.type.Trim().Equals("cell"))?.num),
                    completedCount = completedTasks.Count,
                    pendingCount = pendingTasks.Count,
                    completedTasks = completedTasks,
                    pendingTasks = pendingTasks,
                    thumbUrls = care.careImages == null
                        ? new List<string>()
                        : care.careImages.Where(i => i.image != null && i.image.thumbUrl != null && i.image.thumbUrl.Trim() != "")
                            .Select(i => i.image.thumbUrl)
                            .ToList()
                });
            }

            IEnumerable<CareProgressItem> filtered = (sortOrder != null && sortOrder.Trim().ToLower() == "desc"
                    ? progressItems.OrderByDescending(c => c.create_date)
                    : progressItems.OrderBy(c => c.create_date));
            List<CareProgressItem> ordered = filtered.ToList();

            Dictionary<string, int> taskCountMap = new Dictionary<string, int>();
            foreach (CareProgressItem item in ordered)
            {
                foreach (string taskName in item.pendingTasks.Distinct())
                {
                    if (string.IsNullOrWhiteSpace(taskName))
                    {
                        continue;
                    }
                    if (!taskCountMap.ContainsKey(taskName))
                    {
                        taskCountMap[taskName] = 0;
                    }
                    taskCountMap[taskName] += 1;
                }
            }
            List<CarePendingTaskStat> taskStats = taskCountMap
                .Select(kv => new CarePendingTaskStat { taskName = kv.Key, count = kv.Value })
                .OrderByDescending(s => s.count)
                .ThenBy(s => s.taskName)
                .ToList();

            int total = ordered.Count;
            List<CareProgressItem> paged = ordered.Skip((pageIndex - 1) * pageSize).Take(pageSize).ToList();

            return Ok(new ApiResult<PagedCareProgressItemResult>()
            {
                code = 0,
                message = "",
                data = new PagedCareProgressItemResult { items = paged, total = total, taskStats = taskStats }
            });
        }

        // 会员 + 该装备类型的最近一次安全检查数值，供新单默认预填（身高/体重/脱落值/角度）。
        // 只取 valid=1 且已填过身高的记录（身高是安检必填项，用它当"这条记录确实做过安检"的锚点），
        // 不按 brand/scale 去重——身高体重是顾客本人身体数据、脱落值/角度也常年沿用，取最近一次即可。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMemberLatestSafeCheck([FromQuery] int memberId,
            [FromQuery] string equipment, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            equipment = Util.UrlDecode(equipment).Trim();
            Care care = await _db.care
                .Where(c => c.valid == 1 && c.equipment != null && c.equipment.Trim() == equipment
                    && c.order.member_id == memberId
                    && c.height != null && c.height.Trim() != "")
                .OrderByDescending(c => c.create_date)
                .AsNoTracking().FirstOrDefaultAsync();
            if (care == null)
            {
                return Ok(new ApiResult<object>() { code = 0, message = "", data = null });
            }
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    height = care.height,
                    weight = care.weight,
                    gap = care.gap,
                    front_din = care.front_din,
                    rear_din = care.rear_din,
                    left_angle = care.left_angle,
                    right_angle = care.right_angle,
                    last_care_date = care.create_date
                }
            });
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<Ticket?>>> SupplementOldCustomerCoupon(
            int orderId, int careId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, Util.UrlDecode(sessionKey), sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<Ticket?> { code = 1, message = "没有权限" });
            await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await CareCardSaleService.LockAsync(_db, "care-card-order:" + orderId);
            var order = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId);
            if (order == null || order.type != "养护" || order.valid != 0 || order.recepting != 1 || order.member_id == null)
                return Ok(new ApiResult<Ticket?> { code = 1, message = "养护草稿不可修改" });
            await CareCardSaleService.LockAsync(_db, "recept-old-coupon:" + order.member_id.Value);
            var care = await _db.care.AsTracking().FirstOrDefaultAsync(c => c.id == careId && c.order_id == orderId);
            if (care == null || care.warranty || care.entertain || care.is_cancel || care.use_card || care.coach_card_id != null
                || care.free_wax == 1 || CarePricingRules.AppliesScrapeOnlyPrice(order.shop, care)
                || (CarePricingRules.CountChargeableItems(care) == 0 && !CarePricingRules.AppliesMaintainBoardPrice(care))
                || await _db.care.AsNoTracking().CountAsync(c => c.order_id == orderId) < 2)
                return Ok(new ApiResult<Ticket?> { code = 0, data = null });
            var now = DateTime.Now;
            var tomorrow = now.Date.AddDays(1);
            var available = await _db.ticket.AsNoTracking().Where(t => t.member_id == order.member_id
                && t.template_id == 16 && t.valid == 1 && t.used == 0 && t.shared == 0 && t.is_active == 1
                && (t.start_date == null || t.start_date < tomorrow) && (t.expire_date == null || t.expire_date >= now.Date))
                .OrderBy(t => t.expire_date).ToListAsync();
            if (!string.IsNullOrEmpty(care.ticket_code))
                return Ok(new ApiResult<Ticket?> { code = 0, data = available.FirstOrDefault(t => t.code == care.ticket_code) });
            if (available.Count == 0) return Ok(new ApiResult<Ticket?> { code = 0, data = null });
            var otherCares = await _db.care.AsNoTracking().Where(c => c.order_id == orderId && c.id != careId && !c.is_cancel).ToListAsync();
            var occupied = otherCares.Where(c => !string.IsNullOrWhiteSpace(c.ticket_code)).Select(c => c.ticket_code).ToList();
            var ticket = available.FirstOrDefault(t => !occupied.Contains(t.code));
            if (ticket == null)
            {
                if (await HasOtherAvailableCareBenefit(order, care, otherCares, now))
                    return Ok(new ApiResult<Ticket?> { code = 0, data = null });
                var template = await _db.ticketTemplate.AsNoTracking().FirstOrDefaultAsync(t => t.id == 16 && t.valid == 1);
                if (template == null || string.IsNullOrWhiteSpace(template.name) || (template.biz_type ?? "").Trim() != "养护")
                    return Ok(new ApiResult<Ticket?> { code = 1, message = "老顾客券模板不可用" });
                var expiry = TicketTemplateRules.ResolveTicketExpireDate(template, now);
                if (expiry < now.Date) return Ok(new ApiResult<Ticket?> { code = 1, message = "老顾客券模板已过期" });
                string? code = null;
                for (int i = 0; i < 100; i++)
                {
                    var candidate = Util.GetRandomCode(9);
                    if (!await _db.ticket.AnyAsync(t => t.code == candidate) && !await _db.card.AnyAsync(c => c.card_no == candidate))
                    { code = candidate; break; }
                }
                if (code == null) return Ok(new ApiResult<Ticket?> { code = 1, message = "优惠券编号生成失败" });
                ticket = new Ticket { code = code, template_id = 16, name = template.name.Trim(), memo = (template.memo ?? "").Trim(),
                    member_id = order.member_id, staff_id = staff.id, open_id = available[0].open_id,
                    biz_type = "养护", biz_id = order.id, channel = "养护开单", create_memo = "养护开单补发老顾客券:" + care.id,
                    miniapp_recept_path = (template.miniapp_recept_path ?? "").Trim(), create_date = now, accepted_time = now,
                    start_date = now, expire_date = expiry, valid = 1, is_active = 1, used = 0, shared = 0 };
                _db.ticket.Add(ticket);
            }
            care.ticket_code = ticket.code;
            await _db.SaveChangesAsync();
            await tx.CommitAsync();
            return Ok(new ApiResult<Ticket?> { code = 0, data = ticket });
        }

        // 发新券前在订单锁内复核，避免旧客户端或过期的页面缓存绕过“已有权益不补发”。
        private async Task<bool> HasOtherAvailableCareBenefit(Models.Order order, Care care, List<Care> otherCares, DateTime now)
        {
            var occupiedTickets = otherCares.Where(c => !string.IsNullOrWhiteSpace(c.ticket_code)).Select(c => c.ticket_code).ToList();
            var tomorrow = now.Date.AddDays(1);
            if (!CarePricingRules.AppliesMaintainBoardPrice(care))
            {
                bool otherTicket = await _db.ticket.AsNoTracking().AnyAsync(t => t.member_id == order.member_id
                    && t.valid == 1 && t.is_active == 1 && t.used == 0 && t.shared == 0
                    && (t.start_date == null || t.start_date < tomorrow) && (t.expire_date == null || t.expire_date >= now.Date)
                    && t.template != null && t.template.biz_type == "养护" && !occupiedTickets.Contains(t.code));
                if (otherTicket) return true;
            }
            // 养板和非雪季不适用会员卡或学员卡。
            if (CarePricingRules.AppliesMaintainBoardPrice(care) || !string.IsNullOrWhiteSpace(care.summer)) return false;
            var cards = await _db.punchCard.AsNoTracking().Where(c => c.member_id == order.member_id && c.biz_type == "养护"
                && !c.is_refund && !c.refund_pending).ToListAsync();
            BrandCatalog? brands = null;
            foreach (var card in cards)
            {
                bool season = card.total == null || (card.card_name ?? "").Contains("季卡");
                int occupied = otherCares.Count(c => c.use_card && c.card_id == card.id);
                if (season)
                {
                    if (occupied > 0 || await _db.punchCardUsed.AsNoTracking().AnyAsync(u => u.card_id == card.id && u.valid
                        && u.create_date >= now.Date && u.create_date < tomorrow)) continue;
                    brands ??= await BrandCatalog.LoadAsync(_db);
                    string[] binding = { (card.equip_type ?? "").Trim(), (brands.Display(card.equip_brand_id, card.equip_brand) ?? "").Trim(), (card.equip_scale ?? "").Trim() };
                    if (binding.Any(x => x.Length > 0))
                    {
                        string[] equipment = { (care.equipment ?? "").Trim(), (care.brand ?? "").Trim(), (care.scale ?? "").Trim() };
                        if (binding.Any(x => x.Length == 0) || !binding.SequenceEqual(equipment)) continue;
                    }
                }
                else if ((card.total ?? 0) - (card.punches ?? 0) <= occupied) continue;
                var benefit = new CareCardPreviewItem { name = card.card_name ?? "", total = card.total,
                    projectCount = card.care_project_count, requiresBinding = CareCardRules.RequiresEquipmentBinding(card.total, card.card_name) };
                if (CareCardRules.HasCoveredService(benefit, care)) return true;
            }
            var coachCards = await new CoachPricingService(_db).ListUsableAsync(order.member_id!.Value, "养护", order.shop,
                care, 0, 0, 0, now);
            return coachCards.Any(c => c.applicable);
        }

        // isTest：店员在顾客信息页勾了「这是测试订单」，订单记为测试单（is_test=1）
        [HttpPost]
        public async Task<ActionResult<ApiResult<Models.Order?>>> SaveCareRecept([FromBody] Models.Order order,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid",
            [FromQuery] bool isTest = false, [FromQuery] int? receptCheckinId = null,
            [FromQuery] bool allowReopen = false)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            _db.BrandStaffId = staff.id;
            // 草稿店名保持开单门店，不再把体验中心改记成服务中心（见 OrderController.PlaceCareOrder 的同款说明）。
            // 与选卡、提交、付款共用订单锁，避免迟到的草稿保存覆盖已经提交的主订单。
            await using var draftTransaction = (order.id != 0 || receptCheckinId != null) && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            if (order.id != 0) await CareCardSaleService.LockAsync(_db, "care-card-order:" + order.id);
            var originalDraft = order.id == 0 ? null : await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == order.id);
            if (order.id != 0 && originalDraft != null && (originalDraft.valid != 0 || originalDraft.recepting != 1))
            {
                if (!allowReopen)
                {
                    string msg = await CareCardSaleService.IsLinkedCareAsync(_db, order.id)
                        ? "购卡订单已提交，不能覆盖原养护草稿"
                        : "订单已提交，不能覆盖原养护草稿";
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = msg, data = null });
                }
                try
                {
                    await CareCardSaleService.ReopenUnpaidCareOrderIfNeededAsync(_db, _config, _http, order.id, staff.id, "回退修改养护订单");
                }
                catch (InvalidOperationException ex)
                {
                    return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message, data = null });
                }
                originalDraft = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == order.id);
            }
            if (order.id != 0 && await CareCardSaleService.IsLinkedCareAsync(_db, order.id))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "购卡订单已提交，不能覆盖原养护草稿", data = null });
            // 选卡快照由 CareCardSale 管理，养护草稿的旧客户端负载不能清空或覆盖零售明细。
            order.retails = null;
            if (originalDraft != null)
            {
                if (!string.IsNullOrWhiteSpace(originalDraft.code)) order.code = originalDraft.code;
                if (order.biz_date == default) order.biz_date = originalDraft.biz_date;
                order.create_date = originalDraft.create_date;
                order.staff_id = originalDraft.staff_id ?? staff.id;
                order.dealed = originalDraft.dealed;
                order.closed = originalDraft.closed;
                order.valid = 0;
                order.recepting = 1;
                if (CareCardSaleService.IsSingleOrder(originalDraft))
                {
                    order.order_source = originalDraft.order_source;
                    order.source_order_no = originalDraft.source_order_no;
                    order.sub_type = originalDraft.sub_type;
                    order.total_amount = originalDraft.total_amount;
                    order.paying_amount = originalDraft.paying_amount;
                }
            }
            order.needRender = false;
            // 防级联清理（同 SaveRentRecept）：JSON 往返回来的 member/staff 子图会让 _db.Update(order)
            // 在 TrackGraph 阶段抛 Value cannot be null (key)。本接口只管 order 标量 + cares 子图，
            // member_id / staff_id 标量列不受影响。care 的 tasks 只由 EffectCareOrder / SetTaskStatus 维护，
            // careImages.image 置空只留 image_id 标量，避免把 UploadFile 行标脏。
            order.member = null;
            order.staff = null;
            order.rentals = null;
            for (int i = 0; order.cares != null && i < order.cares.Count; i++)
            {
                Care care = order.cares[i];
                care.order = null;
                care.tasks = null;
                care.pickImage = null;
                for (int j = 0; care.careImages != null && j < care.careImages.Count; j++)
                {
                    care.careImages[j].care = null;
                    care.careImages[j].image = null;
                }
            }
            // 「已核验本人」由后端定，不采信前端带来的值：开单前扫码报到验证过本人的，订单一生成就是 1
            bool linkedReceptMember;
            try { linkedReceptMember = await new ReceptOrderMemberService(_db).PrepareAsync(order, staff.id, receptCheckinId); }
            catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
            var (prevVerified, verified, checkinId) = await new QrCodeController(_db, _config, _http)
                .ResolveReceptOrderVerified(order, staff.id);
            order.wechat_unverified = verified;
            if (order.id == 0)
            {
                if (!isTest && _http.HttpContext.Request.Host.Value != null
                    && _http.HttpContext.Request.Host.Value.Equals("mini.snowmeet.top"))
                {
                    order.is_test = 0;
                }
                else
                {
                    order.is_test = 1;
                }
                order.type = "养护";
                order.staff_id = staff.id;
                order.create_date = DateTime.Now;
                order.valid = 0;
                order.recepting = 1;
                for (int i = 0; order.cares != null && i < order.cares.Count; i++)
                {
                    Care care = order.cares[i];
                    care.valid = 0;
                    care.create_date = DateTime.Now;
                    if (care.member_pick_date.HasValue) care.member_pick_date = care.member_pick_date.Value.Date;
                }
                await _db.order.AddAsync(order);
                await _db.SaveChangesAsync();
                if (linkedReceptMember)
                {
                    await _db.coreDataModLog.AddAsync(ReceptOrderMemberService.ChangeLog(order.id, order.member_id!.Value, staff.id, receptCheckinId!.Value));
                    await _db.SaveChangesAsync();
                }
                if (verified)
                {
                    await _db.coreDataModLog.AddAsync(OrderVerifiedRules.ChangeLog(order.id, true, staff.id, checkinId));
                    await _db.SaveChangesAsync();
                }
            }
            else
            {
                if (verified != prevVerified)
                {
                    await _db.coreDataModLog.AddAsync(OrderVerifiedRules.ChangeLog(order.id, verified, staff.id, checkinId));
                }
                if (isTest)
                {
                    order.is_test = 1;
                }
                var oriCareEquipMap = await _db.care.AsNoTracking()
                    .Where(c => c.order_id == order.id)
                    .ToDictionaryAsync(c => c.id, c => new { c.equipment, c.member_equipment_id });
                for (int i = 0; order.cares != null && i < order.cares.Count; i++)
                {
                    Care care = order.cares[i];
                    if (care.member_pick_date.HasValue) care.member_pick_date = care.member_pick_date.Value.Date;
                    if (care.id == 0)
                    {
                        care.order_id = order.id;
                        care.valid = 0;
                        care.create_date = DateTime.Now;
                    }
                    else
                    {
                        care.valid = 0;
                        care.update_date = DateTime.Now;
                        if ((care.member_equipment_id == null || care.member_equipment_id <= 0)
                            && oriCareEquipMap.TryGetValue(care.id, out var oriInfo)
                            && oriInfo.member_equipment_id != null && oriInfo.member_equipment_id > 0
                            && string.Equals(oriInfo.equipment?.Trim(), care.equipment?.Trim(), StringComparison.Ordinal))
                        {
                            care.member_equipment_id = oriInfo.member_equipment_id;
                        }
                    }
                }
                try
                {
                    _db.Update(order);
                    await _db.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                    throw;
                }
                // 购物车里被删掉的 care 物理删除（连带 care_image 行）。
                // EffectCareOrder 加载 order.cares 不过滤 valid，软删会让已删除的板照样生成任务。
                List<Care> oriCares = await _db.care.Include(c => c.careImages)
                    .Where(c => c.order_id == order.id).AsNoTracking().ToListAsync();
                // 删除一律用 Entry().State = Deleted 而不是 Remove()：Remove 会沿导航图遍历，
                // careImage.care 经 Include fixup 指向 AsNoTracking 加载的 Care 实例，附加时与上面
                // _db.Update(order) 已跟踪的同 id posted Care 撞键 → InvalidOperationException（曾报 care 25631）
                for (int i = 0; i < oriCares.Count; i++)
                {
                    Care ori = oriCares[i];
                    if (order.cares == null || order.cares.Where(c => c.id == ori.id).ToList().Count == 0)
                    {
                        // 以删除瞬间的选券为准：草稿中的旧券可能已经被店员改选。
                        var removed = order.removedCareCoupons?.FirstOrDefault(x => x.careId == ori.id);
                        var code = removed?.ticketCode?.Trim();
                        if (!string.IsNullOrEmpty(code) && originalDraft?.member_id > 0
                            && !(order.cares ?? new List<Care>()).Any(c => c.ticket_code == code))
                        {
                            var ticket = await _db.ticket.AsTracking().FirstOrDefaultAsync(t => t.code == code
                                && t.template_id == 16 && t.biz_type == "养护" && t.biz_id == order.id
                                && t.create_memo != null && t.create_memo.StartsWith("养护开单补发老顾客券:") && t.member_id == originalDraft.member_id
                                && t.valid == 1 && t.is_active == 1 && t.used == 0 && t.shared == 0);
                            if (ticket != null && !await _db.care.AsNoTracking().AnyAsync(c => c.id != ori.id && c.ticket_code == code)
                                && !await _db.discount.AsNoTracking().AnyAsync(d => d.ticket_code == code))
                                _db.ticket.Remove(ticket);
                        }
                        for (int j = 0; ori.careImages != null && j < ori.careImages.Count; j++)
                        {
                            _db.Entry(ori.careImages[j]).State = EntityState.Deleted;
                        }
                        _db.Entry(ori).State = EntityState.Deleted;
                    }
                    else
                    {
                        // 已有 care：payload 里不再包含的照片行显式删除（graph Update 不会删缺失子行）
                        Care posted = order.cares.Where(c => c.id == ori.id).First();
                        for (int j = 0; ori.careImages != null && j < ori.careImages.Count; j++)
                        {
                            CareImage oriImage = ori.careImages[j];
                            if (posted.careImages == null
                                || posted.careImages.Where(ci => ci.id == oriImage.id).ToList().Count == 0)
                            {
                                _db.Entry(oriImage).State = EntityState.Deleted;
                            }
                        }
                    }
                }
                try
                {
                    await _db.SaveChangesAsync();
                }
                catch (Exception ex)
                {
                    Console.WriteLine(ex.Message);
                    throw;
                }
            }
            if (draftTransaction != null) await draftTransaction.CommitAsync();
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
    }

}
