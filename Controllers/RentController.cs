using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Services.CoachPlatform;
using SnowmeetApi.Services.Rent;
using SnowmeetApi.Services.Share;
using SnowmeetApi.Services.Tickets;
using SnowmeetApi.Services;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Models.Users;
using System.Collections;
using SnowmeetApi.Controllers.User;
using SnowmeetApi.Controllers.Order;
using Mono.TextTemplating;
using TencentCloud.Ocr.V20181119.Models;
using NPOI.XSSF.UserModel;
using NPOI.SS.UserModel;
using NPOI.SS.Formula.Functions;
using SQLitePCL;
using Microsoft.CodeAnalysis;
using NPOI.POIFS.Properties;
using Microsoft.EntityFrameworkCore.Metadata.Internal;
namespace SnowmeetApi.Controllers
{
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class RentController : ControllerBase
    {
        private static readonly SemaphoreSlim RentalChargeLock = new SemaphoreSlim(1, 1);
        private static readonly SemaphoreSlim[] AppendSaveLocks = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
        private readonly ApplicationDBContext _db;
        private IConfiguration _config;
        public string _appId = "";
        public bool isStaff = false;
        private IConfiguration _oriConfig;
        private readonly IHttpContextAccessor _httpContextAccessor;
        private readonly DateTime startDate = DateTime.Parse("2020-10-20");
        private MemberController _memberHelper;
        //private OrderOnlinesController _orderHelper;
        public class Balance
        {
            public int id { get; set; }
            public string shop { get; set; }
            public string name { get; set; } = "";
            public string cell { get; set; } = "";
            public DateTime? settleDate { get; set; }
            public double deposit { get; set; } = 0;
            public double refund { get; set; } = 0;
            public double earn { get; set; } = 0;
            public string staff { get; set; } = "";
            public double reparation { get; set; } = 0;
            public double rental { get; set; } = 0;
            public string payMethod { get; set; } = "";
        }
        public RentController(ApplicationDBContext context, IConfiguration config, IHttpContextAccessor httpContextAccessor)
        {
            _db = context;
            _oriConfig = config;
            _config = config.GetSection("Settings");
            _appId = _config.GetSection("AppId").Value.Trim();
            _httpContextAccessor = httpContextAccessor;
            _memberHelper = new MemberController(context, config);
        }
        [HttpGet]
        public ActionResult<ApiResult<ArrayList>> GetRentType()
        {
            ArrayList arr = new ArrayList();
            foreach (object s in Enum.GetNames(typeof(RentPrice.RentType)))
            {
                arr.Add(s.ToString());
            }
            return Ok(new ApiResult<ArrayList>()
            {
                code = 0,
                message = "",
                data = arr
            });
        }
        [HttpGet]
        public ActionResult<ApiResult<ArrayList>> GetDayType()
        {
            ArrayList arr = new ArrayList();
            foreach (object s in Enum.GetNames(typeof(RentPrice.DayType)))
            {
                arr.Add(s.ToString());
            }
            return Ok(new ApiResult<ArrayList>()
            {
                code = 0,
                message = "",
                data = arr
            });
        }
        [HttpGet]
        public ActionResult<ApiResult<ArrayList>> GetSceneType()
        {
            ArrayList arr = new ArrayList();
            foreach (object s in Enum.GetNames(typeof(RentPrice.Scene)))
            {
                arr.Add(s.ToString());
            }
            return Ok(new ApiResult<ArrayList>()
            {
                code = 0,
                message = "",
                data = arr
            });
        }
        [HttpPost("{shopId}")]
        public async Task<ActionResult<ApiResult<List<RentPrice>?>>> UpdateRentPrice([FromRoute] int shopId,
            [FromBody] List<RentPrice> priceList, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<List<RentPrice>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            for (int i = 0; i < priceList.Count; i++)
            {
                RentPrice rentPrice = priceList[i];
                rentPrice.valid = 1;
                rentPrice.staff_id = staff.id;
                if (rentPrice.id == 0)
                {
                    await _db.rentPrice.AddAsync(rentPrice);
                }
                else
                {
                    RentPrice oriPrice = await _db.rentPrice.Where(p => p.id == rentPrice.id).AsNoTracking().FirstOrDefaultAsync();
                    List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<RentPrice>(oriPrice, rentPrice, null, staff.id, "修改租赁商品价格");
                    for (int j = 0; j < logs.Count; j++)
                    {
                        await _db.coreDataModLog.AddAsync(logs[j]);
                    }
                    _db.rentPrice.Entry(rentPrice).State = EntityState.Modified;
                }
            }
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<List<RentPrice>?>()
            {
                code = 0,
                message = "",
                data = priceList
            });

        }
        [HttpGet("{priceId}")]
        public async Task<ActionResult<ApiResult<RentPrice>>> GetRentPriceById(int priceId)
        {
            RentPrice rentPrice = await _db.rentPrice.Where(p => p.id == priceId).AsNoTracking().FirstOrDefaultAsync();
            return Ok(new ApiResult<RentPrice>()
            {
                code = 0,
                message = "",
                data = rentPrice
            });
        }
        [HttpGet("{shopId}")]
        public async Task<ActionResult<ApiResult<List<RentPrice>>>> GetRentPriceList(int shopId, string type, int id, string scene, bool fallbackExperience = false)
        {
            scene = Util.UrlDecode(scene);
            type = Util.UrlDecode(type);
            List<RentPrice> rentPrice = await _db.rentPrice
                .Where(p => p.valid == 1 && p.shop_id == shopId && type.Trim().Equals(p.type)
                && ((type.Trim().Equals("分类") && p.category_id == id)
                || (type.Trim().Equals("套餐") && p.package_id == id))
                && p.scene.Trim().Equals(scene)).AsNoTracking().ToListAsync();
            if (fallbackExperience && await _db.shop.AnyAsync(s => s.id == shopId && s.name.Trim() == "万龙服务中心"))
            {
                int? fallbackId = await _db.shop.Where(s => s.name.Trim() == "万龙体验中心").Select(s => (int?)s.id).FirstOrDefaultAsync();
                if (fallbackId != null)
                {
                    var fallback = await _db.rentPrice.Where(p => p.valid == 1 && p.shop_id == fallbackId && p.type.Trim() == type.Trim()
                        && ((type == "分类" && p.category_id == id) || (type == "套餐" && p.package_id == id))
                        && p.scene.Trim() == scene.Trim()).AsNoTracking().ToListAsync();
                    rentPrice.AddRange(fallback.Where(p => !rentPrice.Any(local =>
                        local.day_type.Trim() == p.day_type.Trim() && local.rent_type.Trim() == p.rent_type.Trim())));
                }
            }
            return Ok(new ApiResult<List<RentPrice>>()
            {
                code = 0,
                message = "",
                data = rentPrice
            });
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<RentCategory?>>> ModCategory(int id, string code, string name,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            name = Util.UrlDecode(name);
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);

            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<List<RentPrice>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentCategory rentCate = await _db.rentCategory.Where(r => r.code.Trim().Equals(code.Trim())).AsNoTracking().FirstOrDefaultAsync();


            if (rentCate != null && rentCate.id != id)
            {
                return Ok(new ApiResult<RentCategory?>()
                {
                    code = 1,
                    message = "编号重复",
                    data = null
                });
            }
            rentCate = await _db.rentCategory.Where(r => r.id == id).AsNoTracking().FirstOrDefaultAsync();
            RentCategory rentCateOri = await _db.rentCategory.Where(r => r.id == id).AsNoTracking().FirstOrDefaultAsync();
            if (rentCate == null)
            {
                return NotFound();
            }
            if (rentCate.code.Trim().Length == code.Trim().Length && !rentCate.code.Trim().Equals(code.Trim()))
            {
                rentCate = await MoveCategory(rentCate.id, code.Trim());
                if (rentCate == null)
                {
                    return NotFound();
                }
            }
            if (!rentCate.name.Trim().Equals(name.Trim()))
            {
                rentCate.name = name;
                rentCate.update_date = DateTime.Now;
                List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<RentCategory>(rentCateOri, rentCate, null, staff.id, "修改租赁商品分类名称或编码");
                for (int j = 0; j < logs.Count; j++)
                {
                    await _db.coreDataModLog.AddAsync(logs[j]);
                }
                _db.rentCategory.Entry(rentCate).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<RentCategory?>()
            {
                code = 0,
                message = "",
                data = rentCate
            });
        }
        [NonAction]
        public async Task<RentCategory> MoveCategory(int id, string code)
        {
            RentCategory rentCategory = await _db.rentCategory.FindAsync(id);
            if (rentCategory == null)
            {
                return null;
            }
            if (rentCategory.code.Length != code.Length
                || !rentCategory.code.Substring(0, code.Length - 2).Equals(code.Substring(0, code.Length - 2)))
            {
                return null;
            }
            var nodeList = await _db.rentCategory
                .Where(r => r.code.Trim().StartsWith(rentCategory.code.Trim()))
                .ToListAsync();
            for (int i = 0; nodeList != null && i < nodeList.Count; i++)
            {
                RentCategory rc = nodeList[i];
                string currentCode = rc.code;
                currentCode = code + currentCode.Substring(code.Length, currentCode.Length - code.Length);
                rc.code = currentCode;
                rc.update_date = DateTime.Now;
                _db.rentCategory.Entry(rc).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            return (RentCategory)((OkObjectResult)(await GetCategory(code)).Result).Value;
        }
        [HttpGet("{code}")]
        public async Task<ActionResult<ApiResult<RentCategory?>>> AddCategoryManual(string code, string name, string sessionKey, string sessionType)
        {
            name = Util.UrlDecode(name);
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            code = code.Trim();
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey);
            if (staff.title_level < 200)
            {
                return Ok(new ApiResult<RentCategory?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }

            RentCategory rc = await _db.rentCategory.Where(r => r.code.Trim().Equals(code.Trim())).FirstOrDefaultAsync();
            if (rc != null)
            {
                return NoContent();
            }
            if (code.Length > 2)
            {
                RentCategory rcFather = await _db.rentCategory
                     .Where(r => r.code.Trim().Equals(code.Substring(0, code.Length - 2))).FirstOrDefaultAsync();
                if (rcFather == null)
                {
                    return NotFound();
                }
            }
            RentCategory rcNew = new RentCategory()
            {
                name = name,
                code = code,
                valid = 1,
                staff_id = staff.id
            };
            await _db.rentCategory.AddAsync(rcNew);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentCategory?>()
            {
                code = 0,
                message = "",
                data = rcNew
            });
        }
        [HttpGet]
        public async Task<ActionResult<RentCategory>> AddCategory(string code, string name, string sessionKey, string sessionType)
        {
            name = Util.UrlDecode(name);
            code = code == null ? "" : code.Trim();
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            List<RentCategory> rcL = await _db.rentCategory
                .Where(c => (c.code.Trim().Length == code.Length + 2 && c.code.Trim().StartsWith(code)))
                .OrderByDescending(c => c.code).ToListAsync();
            string newCode = code;
            if (rcL == null || rcL.Count == 0)
            {
                newCode = newCode + "01";
            }
            else
            {
                RentCategory lastRc = rcL[0];
                int maxV = int.Parse(lastRc.code.Substring(lastRc.code.Length - 2, 2));
                newCode = newCode + (maxV + 1).ToString().PadLeft(2, '0');
            }
            RentCategory rcNew = new RentCategory()
            {
                name = name,
                code = newCode
            };
            await _db.rentCategory.AddAsync(rcNew);
            await _db.SaveChangesAsync();
            return Ok(rcNew);
        }
        //准备废弃3
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<RentCategory>>>> GetAllCategories()
        {
            var topL = await _db.rentCategory.Where(r => (r.code.Trim().Length == 2))
                .OrderBy(r => r.code).AsNoTracking().ToListAsync();
            if (topL == null || topL.Count == 0)
            {
                return BadRequest();
            }
            List<RentCategory> rl = new List<RentCategory>();
            for (int i = 0; i < topL.Count; i++)
            {
                string code = topL[i].code;
                RentCategory rc = await GetSimpleCategory(code);
                rl.Add(rc);
            }
            return Ok(new ApiResult<List<RentCategory>>()
            {
                code = 0,
                message = "",
                data = rl
            });
        }
        [HttpGet]
        public async Task<ActionResult<ICollection<RentCategory>>> GetTopRentCategories()
        {
            var topL = await _db.rentCategory.Where(r => (r.code.Trim().Length == 2))
                .OrderBy(r => r.code).ToListAsync();

            return Ok(new ApiResult<List<RentCategory>>()
            {
                code = 0,
                message = "",
                data = topL
            });
        }
        [HttpGet("{fatherId}")]
        public async Task<ActionResult<ICollection<RentCategory>>> GetSubRentCategories(int fatherId)
        {
            RentCategory father = await _db.rentCategory.Where(c => c.id == fatherId).AsNoTracking().FirstOrDefaultAsync();

            List<RentCategory> topL = await _db.rentCategory.Where(r => (r.code.Trim().Length == 4 && r.code.StartsWith(father.code.Trim())))
                //.Include(c => c.associateCategories.Where(a => a.valid))//.ThenInclude(a => a.category).AsTracking()
                .AsNoTracking()
                .OrderBy(r => r.code).ToListAsync();


            for (int i = 0; i < topL.Count; i++)
            {
                topL[i].associateCategories = await _db.rentCategoryAssociate.Where(a => a.valid && a.category_id == topL[i].id)
                    .Include(a => a.category).AsNoTracking().ToListAsync();
                /*
                for(int j = 0; j < topL[i].associateCategories.Count; j++)
                {
                    topL[i].associateCategories[j].category = await _db.rentCategory
                        .Where(c => c.id == topL[i].associateCategories[j].associate_id)
                        .AsNoTracking().FirstOrDefaultAsync();
                }
                */
            }

            return Ok(new ApiResult<List<RentCategory>>()
            {
                code = 0,
                message = "",
                data = topL
            });
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<RentCategory>> GetCategoryById(int id)
        {
            RentCategory category = await _db.rentCategory.FindAsync(id);
            return await GetCategory(category.code.Trim());
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<ApiResult<RentCategory>>> GetRentCategory(int id)
        {
            RentCategory category = await _db.rentCategory.Where(c => c.id == id).AsNoTracking().FirstOrDefaultAsync();
            category.father = await _db.rentCategory.Where(c => (category.code.StartsWith(c.code))).AsNoTracking().FirstOrDefaultAsync();
            category.associateCategories = await _db.rentCategoryAssociate
                .Where(a => a.valid && a.category_id == id).Include(a => a.category).AsNoTracking().ToListAsync();

            return Ok(new ApiResult<RentCategory>()
            {
                code = 0,
                message = "",
                data = category
            });
        }
        [HttpGet("{code}")]
        public async Task<ActionResult<ApiResult<RentCategory?>>> GetRentCategoryByCode(string code)
        {
            RentCategory category = await GetSimpleCategory(code);
            return Ok(new ApiResult<RentCategory>()
            {
                code = 0,
                message = "",
                data = category
            });
        }
        [NonAction]
        public async Task<RentCategory?> GetSimpleCategory(string code = "")
        {
            code = code.Trim();
            RentCategory rc = await _db.rentCategory
                //.Include(r => r.associateCategories.Where(a => a.valid))//.ThenInclude(c => c.category)
                .AsNoTracking()
                .Where(r => r.code.Trim().Equals(code.Trim())).FirstOrDefaultAsync();
            /*
            for(int i = 0; i < rc.associateCategories.Count; i++)
            {
                rc.associateCategories[i].category = await _db.rentCategory
                    .Where(r => r.id == rc.associateCategories[i].associate_id)
                    .AsNoTracking().FirstOrDefaultAsync();
            }
            */
            if (rc == null)
            {
                return null;
            }
            var rcL = await _db.rentCategory.AsNoTracking().Where(r => r.code.Trim().Length == code.Length + 2
                && r.code.StartsWith(code))
                //.Include(r => r.associateCategories.Where(a => a.valid))//.ThenInclude(c => c.category)
                .AsNoTracking()
                .OrderBy(r => r.code).ToListAsync();
            if (rcL != null && rcL.Count > 0)
            {
                List<RentCategory> children = new List<RentCategory>();
                for (int i = 0; i < rcL.Count; i++)
                {
                    string childCode = rcL[i].code;
                    RentCategory child = await GetSimpleCategory(childCode);
                    child.infoFields = rc.infoFields;
                    child.associateCategories = await _db.rentCategoryAssociate
                        .Where(a => a.category_id == child.id && a.valid)
                        .Include(a => a.category).AsNoTracking().ToListAsync();
                    if (child != null)
                    {
                        children.Add(child);
                    }

                }
                rc.children = children;
            }
            return rc;
        }
        [HttpGet("{code}")]
        public async Task<ActionResult<RentCategory>> GetCategory(string code = "")
        {
            code = code.Trim();
            RentCategory rc = await _db.rentCategory
                .Include(r => r.priceList).Include(r => r.infoFields).Include(r => r.productList)
                //.Include(r => r.associateCategories.Where(r => r.valid))
                .Where(r => r.code.Trim().Equals(code.Trim())).FirstAsync();
            /*
            for(int i = 0; i < rc.associateCategories.Count; i++)
            {
                rc.associateCategories[i].category = await _db.rentCategory
                    .Where(r => r.id == rc.associateCategories[i].associate_id)
                    .AsNoTracking().FirstOrDefaultAsync();
            }
            */
            if (rc == null)
            {
                return NotFound();
            }
            if ((rc.infoFields == null || rc.infoFields.Count == 0) && code.Length > 2)
            {
                RentCategory rcInfo = await _db.rentCategory
                .Include(r => r.priceList)
                .Include(r => r.infoFields)
                .Include(r => r.productList)
                .Where(r => r.code.Trim().Equals(code.Trim().Substring(0, 2))).FirstAsync();
                rc.infoFields = rcInfo.infoFields;
            }
            var rcL = await _db.rentCategory.Include(r => r.priceList).Where(r => r.code.Trim().Length == code.Length + 2
                && r.code.StartsWith(code)).OrderBy(r => r.code).ToListAsync();
            if (rcL != null && rcL.Count > 0)
            {
                List<RentCategory> children = new List<RentCategory>();
                for (int i = 0; i < rcL.Count; i++)
                {
                    RentCategory child = (RentCategory)((OkObjectResult)(await GetCategory(rcL[i].code)).Result).Value;
                    child.infoFields = rc.infoFields;
                    if (child != null)
                    {
                        children.Add(child);
                    }

                }
                rc.children = children;
            }
            if (rc.children != null)
            {
                rc.priceList = null;
            }
            var pList = (from product in rc.productList
                         where product.valid == 1
                         select product).ToList();
            rc.productList = pList;
            rc.associateCategories = await _db.rentCategoryAssociate.Where(c => c.category_id == rc.id && c.valid)
                .Include(a => a.category).AsNoTracking().ToListAsync();
            return Ok(rc);
        }
        [HttpGet("{code}")]
        public async Task<ActionResult> DeleteCategory(string code, string sessionKey, string sessionType)
        {
            RentCategory rc = (RentCategory)((OkObjectResult)(await GetCategory(code)).Result).Value;
            if (rc.children != null)
            {
                return BadRequest();
            }
            _db.rentCategory.Remove(rc);
            await _db.SaveChangesAsync();
            return Ok();
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentCategory>> SetShopCategoryRentPrice(int id, string shop, string dayType, string scene, string price, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            shop = Util.UrlDecode(shop);
            dayType = Util.UrlDecode(dayType);
            scene = Util.UrlDecode(scene);

            RentCategory cate = await _db.rentCategory.Include(r => r.priceList)
                .Where(r => r.id == id).FirstOrDefaultAsync();
            if (cate == null || (cate.children != null && cate.children.Count > 0))
            {
                return NotFound();
            }
            var priceL = await _db.rentPrice.Where(p => (p.type.Trim().Equals("分类")
                && p.category_id == cate.id && p.day_type.Trim().Equals(dayType)
                && p.scene.Trim().Equals(scene) && p.shop.Trim().Equals(shop))).ToListAsync();
            double? numPrice = price.Equals("-") ? null : double.Parse(price);
            if (priceL == null || priceL.Count == 0)
            {
                RentPrice rp = new RentPrice()
                {
                    shop = shop,
                    type = "分类",
                    category_id = cate.id,
                    day_type = dayType,
                    scene = scene,
                    price = numPrice,
                    update_date = DateTime.Now
                };
                await _db.rentPrice.AddAsync(rp);
            }
            else
            {
                RentPrice rp = priceL[0];
                rp.price = numPrice;
                rp.update_date = DateTime.Now;
                _db.rentPrice.Entry(rp).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            RentCategory rc = (RentCategory)((OkObjectResult)(await GetCategory(cate.code.Trim())).Result).Value;
            return Ok(rc);
        }
        [HttpGet("{code}")]
        public async Task<ActionResult<ApiResult<RentCategory?>>> UpdateCategory(string code, string name, double guaranty, string scene, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            name = Util.UrlDecode(name);
            scene = Util.UrlDecode(scene);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey);
            if (staff.title_level < 200)
            {
                return Ok(new ApiResult<RentCategory?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentCategory cate = await _db.rentCategory
            .Where(r => r.code.Trim().Equals(code.Trim())).FirstOrDefaultAsync();
            if (cate == null)
            {
                return NotFound();
            }
            cate.update_date = DateTime.Now;
            if (!cate.name.Trim().Equals(name.Trim()))
            {

                CoreDataModLog logName = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "rent_category",
                    field_name = "name",
                    key_value = cate.id,
                    prev_value = cate.name,
                    current_value = name,
                    is_manual = 1,
                    staff_id = staff.id,
                    manual_memo = "修改分类名称",
                    scene = scene
                };
                cate.name = name.Trim();
                await _db.coreDataModLog.AddAsync(logName);
            }
            //cate.name = name.Trim();
            if (cate.deposit != guaranty)
            {
                CoreDataModLog logDeposit = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "rent_category",
                    field_name = "deposit",
                    key_value = cate.id,
                    prev_value = cate.deposit.ToString(),
                    current_value = guaranty.ToString(),
                    is_manual = 1,
                    staff_id = staff.id,
                    manual_memo = "修改分类名称",
                    scene = scene
                };
                cate.deposit = guaranty;
                await _db.coreDataModLog.AddAsync(logDeposit);
            }
            _db.Entry(cate).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentCategory?>()
            {
                code = 0,
                message = "",
                data = cate
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<RentPackage?>>> AddRentPackage(string name, string description, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentPackage rp = new RentPackage()
            {
                name = Util.UrlDecode(name),
                description = Util.UrlDecode(description),
                valid = 1,
                staff_id = staff.id,
                item_count = 2,
                update_date = DateTime.Now
            };
            await _db.rentPackage.AddAsync(rp);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentPackage?>()
            {
                code = 0,
                message = "",
                data = rp
            });
        }
        [HttpGet("{packageId}")]
        public async Task<ActionResult<ActionResult<RentPackage?>>> RentPackageCategoryAdd(int packageId, int categoryId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }

            RentCategory rentCategory = await _db.rentCategory.FindAsync(categoryId);
            if (rentCategory == null)
            {
                return NotFound();
            }
            RentPackageCategory rpc = await _db.rentPackageCategory
                .Where(r => r.package_id == packageId && r.category_id == rentCategory.id)
                .AsNoTracking().FirstOrDefaultAsync();
            if (rpc == null)
            {
                rpc = new RentPackageCategory()
                {
                    package_id = packageId,
                    category_id = rentCategory.id,
                    update_date = DateTime.Now
                };
                CoreDataModLog log = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "rent_package_category",
                    field_name = "category_id",
                    key_value = packageId,
                    prev_value = "",
                    current_value = categoryId.ToString(),
                    is_manual = 1,
                    staff_id = staff.id,
                    manual_memo = "添加套餐分类",
                    scene = "后台",
                    create_date = DateTime.Now
                };

                await _db.coreDataModLog.AddAsync(log);
                await _db.rentPackageCategory.AddAsync(rpc);
                await _db.SaveChangesAsync();
            }
            RentPackage pr = await _db.rentPackage
                .Include(r => r.rentPackageCategoryList).ThenInclude(r => r.rentCategory)
                .Where(r => r.id == packageId).FirstAsync();
            return Ok(new ApiResult<RentPackage?>()
            {
                code = 0,
                message = "",
                data = pr
            });
        }
        [HttpGet("{packageId}")]
        public async Task<ActionResult<RentPackage>> RentPackageCategoryDel(int packageId, int categoryId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentCategory category = await _db.rentCategory.FindAsync(categoryId);
            if (category == null)
            {
                return NotFound();
            }
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "rent_package_category",
                field_name = "category_id",
                key_value = packageId,
                prev_value = categoryId.ToString(),
                current_value = "",
                is_manual = 1,
                staff_id = staff.id,
                manual_memo = "删除套餐分类",
                scene = "后台",
                create_date = DateTime.Now
            };
            RentPackageCategory rpc = await _db.rentPackageCategory.FindAsync(packageId, category.id);
            _db.rentPackageCategory.Remove(rpc);
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();

            RentPackage pr = await _db.rentPackage
                .Include(r => r.rentPackageCategoryList).ThenInclude(r => r.rentCategory)
                .Where(r => r.id == packageId).FirstAsync();
            return Ok(new ApiResult<RentPackage?>()
            {
                code = 0,
                message = "",
                data = pr
            });
        }
        [HttpGet("{packageId}")]
        public async Task<ActionResult<ApiResult<RentPackage?>>> UpdateRentPackageBaseInfo(int packageId, string name, string description, double deposit,
            string sessionKey, string sessionType, string? shop = null)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            name = Util.UrlDecode(name);
            description = Util.UrlDecode(description);
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                };
            }
            RentPackage p = await _db.rentPackage.Where(p => p.id == packageId).AsNoTracking().FirstOrDefaultAsync();
            RentPackage oriP = await _db.rentPackage.Where(p => p.id == packageId).AsNoTracking().FirstOrDefaultAsync();

            if (p == null)
            {
                return NotFound();
            }
            p.name = Util.UrlDecode(name);
            p.description = Util.UrlDecode(description);
            p.deposit = deposit;
            p.shop = shop;
            p.update_date = DateTime.Now;
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<RentPackage>(oriP, p, null, staff.id, "修改套餐信息");
            for (int i = 0; i < logs.Count; i++)
            {
                await _db.coreDataModLog.AddAsync(logs[i]);
            }
            _db.rentPackage.Entry(p).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentPackage?>()
            {
                code = 0,
                message = "",
                data = p
            });
            //return await GetRentPackage(packageId);
        }
        [HttpGet("{packageId}")]
        public async Task<ActionResult<RentPackage>> SetPackageRentPrice(int packageId, string shop, string dayType, string scene, string price, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            shop = Util.UrlDecode(shop);
            dayType = Util.UrlDecode(dayType);
            scene = Util.UrlDecode(scene);
            RentPackage rentPackage = await _db.rentPackage.FindAsync(packageId);
            if (rentPackage == null)
            {
                return NotFound();
            }
            var priceL = await _db.rentPrice.Where(p => (p.type.Trim().Equals("套餐")
                && p.package_id == packageId && p.day_type.Trim().Equals(dayType)
                && p.scene.Trim().Equals(scene) && p.shop.Trim().Equals(shop))).ToListAsync();
            if (priceL == null || priceL.Count == 0)
            {
                RentPrice rp = new RentPrice()
                {
                    shop = shop,
                    type = "套餐",
                    package_id = packageId,
                    day_type = dayType,
                    scene = scene,
                    price = price.Trim().Equals("-") ? null : double.Parse(price),
                    update_date = DateTime.Now
                };
                await _db.rentPrice.AddAsync(rp);
            }
            else
            {
                RentPrice rp = priceL[0];
                rp.price = price.Trim().Equals("-") ? null : double.Parse(price);
                rp.update_date = DateTime.Now;
                _db.rentPrice.Entry(rp).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            ApiResult<RentPackage> packageResult = (ApiResult<RentPackage>)(((OkObjectResult)((await GetRentPackage(packageId)).Result)).Value);
            return Ok(packageResult.data);
        }
        [HttpGet("{categoryId}")]
        public async Task<ActionResult<RentCategoryInfoField>> CategoryInfoFieldAdd(int categoryId, string fieldName, int sort, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            fieldName = Util.UrlDecode(fieldName);
            RentCategoryInfoField field = await _db.rentCategoryInfoField
                .Where(f => f.category_id == categoryId && f.field_name.Trim().Equals(fieldName.Trim()))
                .FirstOrDefaultAsync();
            if (field == null)
            {

                field = new RentCategoryInfoField()
                {
                    id = 0,
                    category_id = categoryId,
                    field_name = fieldName,
                    is_delete = 0,
                    sort = sort,
                    update_date = DateTime.Now
                };
                await _db.rentCategoryInfoField.AddAsync(field);
            }
            else
            {
                field.sort = sort;
                field.is_delete = 0;
                _db.rentCategoryInfoField.Entry(field).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            return Ok(field);
        }
        [HttpGet("{fieldId}")]
        public async Task<ActionResult<RentCategoryInfoField>> CategoryInfoFieldMod(int fieldId, string fieldName, int sort, bool delete, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            RentCategoryInfoField field = await _db.rentCategoryInfoField.FindAsync(fieldId);
            if (field == null)
            {
                return NotFound();
            }
            field.field_name = Util.UrlDecode(fieldName);
            field.sort = sort;
            field.is_delete = delete ? 1 : 0;
            _db.rentCategoryInfoField.Entry(field).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(field);
        }
        [HttpGet("{categoryId}")]
        public async Task<ActionResult<ApiResult<RentProduct?>>> AddRentProduct(int categoryId, string? shop, string name, string sessionKey, string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentProduct?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentProduct p = new RentProduct()
            {
                id = 0,
                category_id = categoryId,
                shop = shop,
                name = name.Trim(),
                staff_id = staff.id,
                valid = 1
            };
            await _db.rentProduct.AddAsync(p);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentProduct?>()
            {
                code = 0,
                message = "",
                data = p
            });
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<RentProduct?>>> ModRentProduct(RentProduct rentProduct,
            [FromQuery] string sessionKey, [FromQuery] string sessionType)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentProduct?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentProduct ori = await _db.rentProduct.AsNoTracking().Where(p => p.id == rentProduct.id).FirstOrDefaultAsync();
            if (ori == null)
            {
                return NotFound();
            }
            // 返回的不可用状态是时间段的实时计算结果，不能覆盖库存基础状态。
            rentProduct.status = ori.status;
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<RentProduct>(ori, rentProduct, null, staff.id, "修改租赁商品基础信息");
            for (int i = 0; i < logs.Count; i++)
            {
                await _db.coreDataModLog.AddAsync(logs[i]);
            }
            _db.rentProduct.Entry(rentProduct).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentProduct?>()
            {
                code = 0,
                message = "",
                data = rentProduct
            });
        }
        [HttpGet("{productId}")]
        public async Task<ActionResult<ApiResult<RentProduct?>>> GetRentProduct(int productId)
        {
            var productList = await _db.rentProduct.Where(p => p.id == productId)
                .Include(p => p.images)
                .Include(p => p.detailInfo)
                .AsNoTracking().ToListAsync();
            if (productList == null || productList.Count == 0)
            {
                return NotFound();
            }
            RentProduct product = productList[0];
            await new RentProductAvailability(_db).ApplyAsync(new[] { product }, DateTime.Now);
            RentCategory category = (RentCategory)((OkObjectResult)((await GetCategoryById(product.category_id)).Result)).Value;
            for (int i = 0; i < category.infoFields.Count; i++)
            {
                bool exists = false;
                for (int j = 0; j < product.detailInfo.Count; j++)
                {
                    if (product.detailInfo[j].field_id == category.infoFields[i].id)
                    {
                        exists = true;
                        product.detailInfo[j].fieldName = category.infoFields[i].field_name.Trim();
                        product.detailInfo[j].field = category.infoFields[i];
                    }
                }
                if (!exists)
                {
                    RentProductDetailInfo info = new RentProductDetailInfo()
                    {
                        product_id = product.id,
                        field_id = category.infoFields[i].id,
                        info = "",
                        update_date = DateTime.Now,
                        fieldName = category.infoFields[i].field_name.Trim(),
                        field = category.infoFields[i]

                    };
                    product.detailInfo.Add(info);
                }
            }
            return Ok(new ApiResult<RentProduct?>()
            {
                code = 0,
                message = "",
                data = product
            });
        }
        public class RentProductUnavailabilityInput
        {
            public int? id { get; set; }
            public DateTime? start_time { get; set; }
            public DateTime? end_time { get; set; }
        }

        [HttpGet("{productId}")]
        public async Task<ActionResult<ApiResult<List<RentProductUnavailability>>>> GetRentProductUnavailability(int productId)
        {
            var list = await _db.rentProductUnavailability.AsNoTracking()
                .Where(x => x.rent_product_id == productId && x.valid == 1)
                .OrderByDescending(x => x.id).ToListAsync();
            return Ok(new ApiResult<List<RentProductUnavailability>> { code = 0, data = list });
        }

        [HttpPost("{productId}")]
        public async Task<ActionResult<ApiResult<RentProductUnavailability>>> AddRentProductUnavailability(int productId,
            [FromBody] RentProductUnavailabilityInput input, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, Util.UrlDecode(sessionKey), Util.UrlDecode(sessionType));
            if (staff == null || staff.title_level < 200)
                return Ok(new ApiResult<RentProductUnavailability> { code = 1, message = "没有权限" });
            if (input == null || (input.start_time.HasValue && input.end_time.HasValue && input.start_time >= input.end_time))
                return Ok(new ApiResult<RentProductUnavailability> { code = 1, message = "结束时间必须晚于开始时间" });
            if (!await _db.rentProduct.AnyAsync(p => p.id == productId && p.valid == 1))
                return Ok(new ApiResult<RentProductUnavailability> { code = 1, message = "租赁物不存在" });
            RentProductUnavailability record;
            if (input.id.HasValue)
            {
                record = await _db.rentProductUnavailability.FirstOrDefaultAsync(x => x.id == input.id && x.rent_product_id == productId && x.valid == 1);
                if (record == null) return Ok(new ApiResult<RentProductUnavailability> { code = 1, message = "记录不存在" });
                record.start_time = input.start_time;
                record.end_time = input.end_time;
                record.staff_id = staff.id;
                _db.Entry(record).State = EntityState.Modified;
            }
            else
            {
                record = new RentProductUnavailability { rent_product_id = productId, start_time = input.start_time,
                    end_time = input.end_time, staff_id = staff.id };
                _db.rentProductUnavailability.Add(record);
            }
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentProductUnavailability> { code = 0, data = record });
        }

        [HttpPost("{id}")]
        public async Task<ActionResult<ApiResult<object>>> DeleteRentProductUnavailability(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, Util.UrlDecode(sessionKey), Util.UrlDecode(sessionType));
            if (staff == null || staff.title_level < 200)
                return Ok(new ApiResult<object> { code = 1, message = "没有权限" });
            var record = await _db.rentProductUnavailability.FirstOrDefaultAsync(x => x.id == id && x.valid == 1);
            if (record == null) return Ok(new ApiResult<object> { code = 1, message = "记录不存在" });
            record.valid = 0;
            _db.Entry(record).Property(x => x.valid).IsModified = true;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object> { code = 0 });
        }

        [HttpPost("{productId}")]
        public async Task<ActionResult<ApiResult<RentProduct?>>> UpdateRentProductDetailInfo(int productId,
            [FromQuery] string sessionKey, [FromQuery] string sessionType, List<RentProductDetailInfo> details)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member.is_admin != 1)
            {
                return BadRequest();
            }
            for (int i = 0; i < details.Count; i++)
            {
                RentProductDetailInfo info = details[i];

                RentProductDetailInfo oriInfo = await _db.rentProductDetailInfo.FindAsync(productId, info.field_id);
                if (oriInfo != null)
                {
                    oriInfo.info = info.info.Trim();
                    _db.rentProductDetailInfo.Entry(oriInfo).State = EntityState.Modified;
                    await _db.SaveChangesAsync();

                }
                else
                {
                    info.update_date = DateTime.Now;
                    await _db.rentProductDetailInfo.AddAsync(info);
                    await _db.SaveChangesAsync();
                }
            }
            return await GetRentProduct(productId);
        }
        [HttpPost("{productId}")]
        public async Task<ActionResult<ApiResult<RentProduct?>>> SetRentProductImage(int productId, [FromQuery] string sessionKey,
            [FromQuery] string sessionType, string[] images)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            sessionType = Util.UrlDecode(sessionType);
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentProduct?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            var imageList = await _db.rentProductImage.Where(i => i.product_id == productId).ToListAsync();
            for (int i = 0; i < imageList.Count; i++)
            {
                _db.rentProductImage.Remove(imageList[i]);
            }
            await _db.SaveChangesAsync();
            for (int i = 0; i < images.Length; i++)
            {
                RentProductImage img = new RentProductImage()
                {
                    id = 0,
                    product_id = productId,
                    image_url = images[i].Trim(),
                    sort = i,
                    update_date = DateTime.Now
                };
                await _db.rentProductImage.AddAsync(img);
            }
            await _db.SaveChangesAsync();
            return await GetRentProduct(productId);
        }
        [HttpGet]
        public async Task UpdateFinishDateByRefund()
        {
            List<RentOrder> rentList = await _db.RentOrder
                .Include(r => r.order)
                    .ThenInclude(o => o.paymentList.Where(p => p.status.Trim().Equals("支付成功")))
                        .ThenInclude(p => p.refunds.Where(r => (!r.refund_id.Trim().Equals("") || r.state == 1)))
                .Where(r => r.finish_date == null && r.closed == 0 && r.order_id != 0)
                .ToListAsync();
            for (int i = 0; i < rentList.Count; i++)
            {
                RentOrder order = rentList[i];
                if (order.refunds.Count > 0)
                {
                    var dateList = (from refund in order.refunds
                                    orderby refund.create_date descending
                                    select refund.create_date).ToList();
                    order.finish_date = (DateTime)dateList[0];
                    _db.RentOrder.Entry(order).State = EntityState.Modified;
                }
            }
            await _db.SaveChangesAsync();
        }
        [HttpGet]
        public async Task UpdateFinishDateByReturn()
        {
            List<RentOrder> rentList = await _db.RentOrder
                .Include(r => r.details)
                .Include(r => r.order)
                    .ThenInclude(o => o.paymentList.Where(p => p.status.Trim().Equals("支付成功")))
                        .ThenInclude(p => p.refunds.Where(r => (!r.refund_id.Trim().Equals("") || r.state == 1)))
                .Where(r => r.finish_date == null && r.closed == 0
                ).OrderByDescending(r => r.id).ToListAsync();
            for (int i = 0; i < rentList.Count; i++)
            {
                RentOrder order = rentList[i];
                if (order.order_id != 0 && order.refunds.Count > 0)
                {
                    continue;
                }
                if (order.details.Count > 0)
                {
                    var l = (from detail in order.details
                             where (detail.deposit_type.Trim().Equals("立即租赁")
                             && !detail.status.Equals("已归还")
                             && !detail.status.Equals("未领取"))
                             select detail.id)
                        .ToList();
                    if (l.Count > 0)
                    {
                        continue;
                    }
                    var lDate = (from detail in order.details
                                 where detail.status.Equals("已归还")
                                 orderby detail.real_end_date descending
                                 select detail.real_end_date)
                        .ToList();
                    if (lDate.Count > 0)
                    {
                        order.finish_date = (DateTime)lDate[0];
                        _db.RentOrder.Entry(order).State = EntityState.Modified;
                    }
                    else
                    {
                        l = (from detail in order.details
                             where (detail.deposit_type.Trim().Equals("立即租赁") && !detail.status.Equals("未领取"))
                             select detail.id).ToList();
                        if (l.Count == 0 && order.create_date < DateTime.Now.AddHours(-12))
                        {
                            order.closed = 1;
                            _db.RentOrder.Entry(order).State = EntityState.Modified;
                        }
                    }
                }
                else
                {
                    order.closed = 1;
                    _db.RentOrder.Entry(order).State = EntityState.Modified;

                }
            }
            await _db.SaveChangesAsync();
        }
        [NonAction]
        public async Task StartRent(int rentId)
        {
            RentOrder order = await _db.RentOrder.FindAsync(rentId);
            List<RentOrderDetail> rentItemList = await _db.RentOrderDetail
                .Where(i => i.rent_list_id == rentId && i.valid == 1).ToListAsync();
            for (int i = 0; rentItemList != null && i < rentItemList.Count; i++)
            {
                RentOrderDetail detail = rentItemList[i];
                RentOrderDetailLog log;
                switch (detail.deposit_type.Trim())
                {
                    case "立即租赁":
                        detail.start_date = DateTime.Now;
                        detail.rent_status = RentOrderDetail.RentStatus.已发放.ToString();
                        detail.update_date = DateTime.Now;
                        detail.pick_date = DateTime.Now;
                        _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                        log = new RentOrderDetailLog()
                        {
                            id = 0,
                            detail_id = detail.id,
                            status = RentOrderDetailLog.Status.已发放.ToString(),
                            staff_open_id = order.staff_open_id,
                            create_date = DateTime.Now
                        };
                        await _db.rentOrderDetailLog.AddAsync(log);
                        log = new RentOrderDetailLog()
                        {
                            id = 0,
                            detail_id = detail.id,
                            status = RentOrderDetailLog.Status.开始计费.ToString(),
                            staff_open_id = order.staff_open_id,
                            create_date = DateTime.Now
                        };
                        await _db.rentOrderDetailLog.AddAsync(log);
                        break;
                    case "延时租赁":
                        detail.update_date = DateTime.Now;
                        detail.rent_status = RentOrderDetail.RentStatus.已发放.ToString();
                        detail.pick_date = DateTime.Now;
                        detail.update_date = DateTime.Now;
                        _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                        log = new RentOrderDetailLog()
                        {
                            id = 0,
                            detail_id = detail.id,
                            status = RentOrderDetailLog.Status.已发放.ToString(),
                            staff_open_id = order.staff_open_id,
                            create_date = DateTime.Now
                        };
                        await _db.rentOrderDetailLog.AddAsync(log);
                        break;
                    case "预约租赁":
                        detail.rent_status = RentOrderDetail.RentStatus.未领取.ToString();
                        detail.update_date = DateTime.Now;
                        _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                        break;
                    case "先租后取":
                        detail.start_date = DateTime.Now;
                        detail.update_date = DateTime.Now;
                        detail.rent_status = RentOrderDetail.RentStatus.未领取.ToString();
                        _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                        log = new RentOrderDetailLog()
                        {
                            id = 0,
                            detail_id = detail.id,
                            status = RentOrderDetailLog.Status.开始计费.ToString(),
                            staff_open_id = order.staff_open_id,
                            create_date = DateTime.Now
                        };
                        await _db.rentOrderDetailLog.AddAsync(log);
                        break;
                    case "预付押金":
                        detail.update_date = DateTime.Now;
                        detail.rent_status = RentOrderDetail.RentStatus.未领取.ToString();
                        _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                        break;
                    default:
                        break;
                }
            }
            await _db.SaveChangesAsync();
        }
        [NonAction]
        public async Task StartRent_bak(int rentId)
        {
            var rentItemList = await _db.RentOrderDetail.Where(i => i.rent_list_id == rentId).ToListAsync();
            for (int i = 0; rentItemList != null && i < rentItemList.Count; i++)
            {
                RentOrderDetail detail = rentItemList[i];
                if (detail.deposit_type.Trim().Equals("立即租赁"))
                {
                    DateTime nowTime = DateTime.Now;
                    if (detail.start_date == null)
                    {
                        detail.start_date = DateTime.Now;
                    }
                    else
                    {
                        DateTime startDate = (DateTime)detail.start_date;
                        startDate = startDate.AddHours(nowTime.Hour).AddMinutes(nowTime.Minute)
                            .AddSeconds(nowTime.Second).AddMilliseconds(nowTime.Millisecond);
                        detail.start_date = startDate;
                    }
                    _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
                }
            }
            await _db.SaveChangesAsync();
        }
        [HttpGet("{code}")]
        public async Task<ActionResult<SnowmeetApi.Models.Rent.RentItem>> GetRentItem(string code, string shop)
        {
            var rentItemList = await _db.RentItem.Where(r => r.code.Trim().Equals(code.Trim())).ToListAsync();
            if (rentItemList != null && rentItemList.Count > 0)
            {
                SnowmeetApi.Models.Rent.RentItem item = rentItemList[0];
                if (item.rental == 0)
                {
                    item.rental = item.GetRental(shop);
                }
                //item.rental_reserve = item.rental_member;
                return Ok(item);
            }
            else
            {
                return NotFound();
            }
        }
        [NonAction]
        public async Task<List<RentOrder>> GetAllFinishedRentOrder()
        {
            DateTime startDate = DateTime.Parse("2024-10-1");
            DateTime endDate = DateTime.Parse("2025-5-1");
            List<RentOrder> rList = await _db.RentOrder
                .Where(r => (r.finish_date >= startDate.Date && r.finish_date <= endDate.Date && r.closed == 0))
                .Include(r => r.receptMsa).ThenInclude(m => m.member)
                .Include(r => r.order).ThenInclude(o => o.paymentList.Where(p => p.status.Equals("支付成功")))
                    .ThenInclude(p => p.msa).ThenInclude(m => m.member)
                .Include(r => r.order).ThenInclude(o => o.paymentList.Where(p => p.status.Equals("支付成功")))
                    .ThenInclude(p => p.refunds.Where(r => r.state == 1 || !r.refund_id.Trim().Equals("")))
                .Include(r => r.additionalPayments.Where(a => a.is_paid == 1))
                    .ThenInclude(a => a.order).ThenInclude(o => o.paymentList.Where(p => p.status.Equals("支付成功")))
                        .ThenInclude(p => p.msa).ThenInclude(m => m.member)
                .Include(r => r.additionalPayments.Where(a => a.is_paid == 1))
                    .ThenInclude(a => a.order).ThenInclude(o => o.paymentList.Where(p => p.status.Equals("支付成功")))
                        .ThenInclude(p => p.refunds.Where(r => r.state == 1 || !r.refund_id.Trim().Equals("")))
                .Include(r => r.details.Where(d => d.valid == 1).OrderByDescending(d => d.id)).ThenInclude(d => d.log)
                    .ThenInclude(d => d.msa).ThenInclude(m => m.member)
                .OrderByDescending(o => o.id).AsNoTracking().ToListAsync();
            return rList;
        }
        [NonAction]
        public void ExportExcelCreateHead(XSSFWorkbook workbook, ISheet sheet, string[] commonHead, string[] paymentHead,
            string[] refundHead, int maxPaymentCount, int maxRefundCount)
        {
            List<string> headList = new List<string>();
            for (int i = 0; i < commonHead.Length; i++)
            {
                headList.Add(commonHead[i]);

            }
            for (int i = 0; i < maxPaymentCount; i++)
            {
                for (int j = 0; j < paymentHead.Length; j++)
                {
                    headList.Add(paymentHead[j] + (i + 1).ToString());
                }
            }
            for (int i = 0; i < maxRefundCount; i++)
            {
                for (int j = 0; j < refundHead.Length; j++)
                {
                    headList.Add(refundHead[j] + (i + 1).ToString());
                }
            }
            IFont headFont = workbook.CreateFont();
            headFont.Color = NPOI.HSSF.Util.HSSFColor.White.Index;
            headFont.IsBold = true;
            ICellStyle headStyle = workbook.CreateCellStyle();
            headStyle.Alignment = HorizontalAlignment.Center;
            headStyle.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Black.Index;
            headStyle.FillPattern = FillPattern.SolidForeground;
            headStyle.SetFont(headFont);
            headStyle.VerticalAlignment = VerticalAlignment.Center;
            IRow headRow = sheet.CreateRow(0);
            headRow.Height = 500;
            for (int i = 0; i < headList.Count; i++)
            {
                ICell headCell = headRow.CreateCell(i);
                headCell.SetCellValue(headList[i].Trim());
                headCell.SetCellType(CellType.String);
                headCell.CellStyle = headStyle;
                if (i < commonHead.Length)
                {
                    switch (i)
                    {
                        case 0:

                        case 2:

                            sheet.SetColumnWidth(i, 1000);
                            break;
                        case 3:
                        case 22:
                        case 25:
                        case 26:
                        case 9:
                        case 10:
                        case 14:
                        case 15:
                        case 16:
                        case 1:
                            sheet.SetColumnWidth(i, 3500);
                            break;

                        case 5:
                        case 7:
                        case 27:
                        case 30:
                        case 32:
                        case 34:
                            sheet.SetColumnWidth(i, 3000);
                            break;
                        case 6:
                        case 8:
                        case 28:
                        case 31:
                        case 33:
                        case 35:
                            sheet.SetColumnWidth(i, 2500);
                            break;
                        case 4:
                        case 18:
                        case 29:
                        case 36:

                            sheet.SetColumnWidth(i, 3500);
                            break;
                        case 17:
                            sheet.SetColumnWidth(i, 10000);
                            break;
                        default:

                            break;
                    }
                }
                else if (i < commonHead.Length + maxPaymentCount * paymentHead.Length)
                {
                    switch ((i - commonHead.Length) % paymentHead.Length)
                    {
                        case 0:
                            sheet.SetColumnWidth(i, 3500);
                            break;
                        case 2:
                        case 3:
                            sheet.SetColumnWidth(i, 7200);
                            break;
                        case 4:
                            sheet.SetColumnWidth(i, 2900);
                            break;
                        case 5:
                            sheet.SetColumnWidth(i, 3000);
                            break;
                        case 6:
                            sheet.SetColumnWidth(i, 2500);
                            break;
                        case 7:
                            sheet.SetColumnWidth(i, 3500);
                            break;
                        default:
                            break;
                    }
                }
                else
                {
                    switch ((i - commonHead.Length - maxPaymentCount * paymentHead.Length) % refundHead.Length)
                    {
                        case 0:
                            sheet.SetColumnWidth(i, 7200);
                            break;
                        case 1:
                            sheet.SetColumnWidth(i, 11000);
                            break;
                        case 2:
                            sheet.SetColumnWidth(i, 2900);
                            break;
                        case 3:
                            sheet.SetColumnWidth(i, 3000);
                            break;
                        case 4:
                            sheet.SetColumnWidth(i, 2500);
                            break;
                        case 5:
                            sheet.SetColumnWidth(i, 3500);
                            break;
                        default:
                            break;
                    }

                }
            }
        }
        [NonAction]
        public async Task ExportExcelInsertData(XSSFWorkbook workbook, ISheet sheet, List<RentOrder> l,
            string[] commonHead, string[] paymentHead, string[] refundHead, int maxPaymentCount, int maxRefundCount)
        {
            string nullStr = "【-】";
            int index = 0;
            int subIndex = 0;
            IFont fontProblem = workbook.CreateFont();
            fontProblem.Color = NPOI.HSSF.Util.HSSFColor.Red.Index;
            IFont fontHidden = workbook.CreateFont();
            fontHidden.Color = NPOI.HSSF.Util.HSSFColor.Grey50Percent.Index;
            IFont fontUseDeposit = workbook.CreateFont();
            fontUseDeposit.Color = NPOI.HSSF.Util.HSSFColor.Blue.Index;
            IFont fontUseCard = workbook.CreateFont();
            fontUseDeposit.Color = NPOI.HSSF.Util.HSSFColor.Green.Index;
            IDataFormat format = workbook.CreateDataFormat();
            for (int i = 0; i < l.Count; i++)
            {
                ICellStyle styleText = workbook.CreateCellStyle();
                styleText.Alignment = HorizontalAlignment.Center;
                styleText.DataFormat = format.GetFormat("General");
                ICellStyle styleMoney = workbook.CreateCellStyle();
                styleMoney.DataFormat = format.GetFormat("¥#,##0.00");
                ICellStyle styleMoneyProblem = workbook.CreateCellStyle();
                styleMoneyProblem.DataFormat = format.GetFormat("¥#,##0.00");
                styleMoneyProblem.SetFont(fontProblem);
                ICellStyle styleNum = workbook.CreateCellStyle();
                styleNum.DataFormat = format.GetFormat("0");
                ICellStyle styleDate = workbook.CreateCellStyle();
                styleDate.DataFormat = format.GetFormat("yyyy-MM-dd");
                ICellStyle styleTime = workbook.CreateCellStyle();
                styleTime.DataFormat = format.GetFormat("HH:mm:ss");
                RentOrder o = l[i];
                string type = "正常";
                if (o.hide == 1)
                {
                    styleText.SetFont(fontHidden);
                    styleDate.SetFont(fontHidden);
                    styleMoney.SetFont(fontHidden);
                    styleTime.SetFont(fontHidden);
                    styleNum.SetFont(fontHidden);
                    type = "隐匿";
                }
                for (int j = 0; j < o.payments.Count; j++)
                {
                    if (o.payments[j].pay_method.Trim().Equals("储值支付"))
                    {
                        styleText.SetFont(fontUseDeposit);
                        styleDate.SetFont(fontUseDeposit);
                        styleMoney.SetFont(fontUseDeposit);
                        styleTime.SetFont(fontUseDeposit);
                        styleNum.SetFont(fontUseDeposit);
                        type = "储值";
                        break;
                    }
                }
                if (o.totalCharge - o.totalCharge < 0)
                {
                    styleText.SetFont(fontProblem);
                    styleDate.SetFont(fontProblem);
                    styleMoney.SetFont(fontProblem);
                    styleTime.SetFont(fontProblem);
                    styleNum.SetFont(fontProblem);
                }
                if (o.pay_option.Equals("次卡支付"))
                {
                    type = "次卡";
                    styleText.SetFont(fontUseCard);
                    styleDate.SetFont(fontUseCard);
                    styleMoney.SetFont(fontUseCard);
                    styleTime.SetFont(fontUseCard);
                    styleNum.SetFont(fontUseCard);
                }
                if (o.pay_option.Equals("招待"))
                {
                    type = "招待";
                    styleDate.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Yellow.Index;
                    styleDate.FillPattern = FillPattern.SolidForeground;
                    styleTime.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Yellow.Index;
                    styleTime.FillPattern = FillPattern.SolidForeground;
                    styleNum.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Yellow.Index;
                    styleNum.FillPattern = FillPattern.SolidForeground;
                    styleMoney.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Yellow.Index;
                    styleMoney.FillPattern = FillPattern.SolidForeground;
                    styleText.FillForegroundColor = NPOI.HSSF.Util.HSSFColor.Yellow.Index;
                    styleText.FillPattern = FillPattern.SolidForeground;
                }
                index++;
                for (int j = 0; j < o.details.Count; j++)
                {
                    RentOrderDetail detail = o.details[j];
                    if (detail.returnStaffName.Trim().Equals(""))
                    {
                        await _db.RentOrderDetail.Entry(detail).Reference(d => d.returnMsa).LoadAsync();
                        if (detail.returnMsa != null)
                        {
                            await _db.memberSocialAccount.Entry(detail.returnMsa).Reference(m => m.member).LoadAsync();
                        }
                    }
                    subIndex++;
                    IRow dr = sheet.CreateRow(subIndex);
                    dr.Height = 500;
                    for (int k = 0; k < commonHead.Length; k++)
                    {
                        ICell cell = dr.CreateCell(k);
                        bool needMerge = false;
                        switch (k)
                        {
                            case 0:
                                if (j == 0)
                                {
                                    cell.SetCellValue(index);
                                    cell.CellStyle = styleNum;
                                }
                                needMerge = true;
                                break;
                            case 1:
                                cell.SetCellValue(subIndex);
                                cell.CellStyle = styleNum;
                                break;
                            case 2:
                                if (j == 0)
                                {
                                    cell.SetCellValue(type);
                                    cell.CellStyle = styleText;
                                }
                                needMerge = true;
                                break;
                            case 3:
                                if (j == 0)
                                {
                                    cell.SetCellValue(o.id);
                                    cell.CellStyle = styleNum;
                                }

                                needMerge = true;
                                break;
                            case 4:
                                if (j == 0)
                                {
                                    cell.SetCellValue(o.shop.Trim());
                                    cell.CellStyle = styleText;
                                }

                                needMerge = true;

                                break;
                            case 5:
                                if (j == 0)
                                {
                                    cell.SetCellValue(o.create_date);
                                    cell.CellStyle = styleDate;
                                }

                                needMerge = true;

                                break;
                            case 6:
                                if (j == 0)
                                {
                                    cell.SetCellValue(o.create_date);
                                    cell.CellStyle = styleTime;
                                }

                                needMerge = true;

                                break;
                            case 7:
                                if (j == 0)
                                {
                                    cell.SetCellValue((DateTime)o.finish_date);
                                    cell.CellStyle = styleDate;
                                }

                                needMerge = true;

                                break;
                            case 8:
                                if (j == 0)
                                {
                                    cell.SetCellValue((DateTime)o.finish_date);
                                    cell.CellStyle = styleTime;
                                }

                                needMerge = true;

                                break;
                            case 9:

                                cell.SetCellValue(j == 0 ? o.totalDeposit : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;

                                break;
                            case 10:
                                double totalRental = o.totalRental;
                                cell.SetCellValue(j == 0 ? totalRental : 0);
                                if (totalRental < 0)
                                {
                                    cell.CellStyle = styleMoneyProblem;
                                }
                                else
                                {
                                    cell.CellStyle = styleMoney;
                                }
                                needMerge = true;
                                break;
                            case 11:
                                cell.SetCellValue(j == 0 ? o.totalReparation : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;

                                break;
                            case 12:
                                cell.SetCellValue(j == 0 ? o.totalOvertimeCharge : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;

                                break;
                            case 13:
                                cell.SetCellValue(j == 0 ? o.totalDiscount : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;

                                break;
                            case 14:
                                cell.SetCellValue(j == 0 ? o.totalCharge : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;

                                break;
                            case 15:
                                cell.SetCellValue(j == 0 ? o.totalRefund : 0);
                                cell.CellStyle = styleMoney;
                                needMerge = true;
                                break;
                            case 16:
                                double totalEarn = o.totalEarn;
                                cell.SetCellValue(j == 0 ? totalEarn : 0);
                                if (totalEarn != o.totalRental + o.totalOvertimeCharge + o.totalReparation)
                                {
                                    cell.CellStyle = styleMoneyProblem;
                                }
                                else
                                {
                                    cell.CellStyle = styleMoney;
                                }
                                needMerge = true;
                                break;
                            case 17:
                                string memo = o.memo + (o.order != null && o.order.memo != null ? o.order.memo.Trim() : "");
                                cell.SetCellValue(memo);
                                cell.CellStyle = styleText;
                                needMerge = true;
                                break;
                            case 18:
                                if (j == 0)
                                {
                                    cell.SetCellValue((o.receptMsa == null) ? "" : o.receptMsa.member.real_name);
                                    cell.CellStyle = styleText;
                                }

                                needMerge = true;
                                break;
                            case 19:
                                cell.SetCellValue(detail.rent_item_code);
                                cell.CellStyle = styleText;
                                break;
                            case 20:
                                cell.SetCellValue(detail.rent_item_class);
                                cell.CellStyle = styleText;
                                break;
                            case 21:
                                cell.SetCellValue(detail.rent_item_name);
                                cell.CellStyle = styleText;
                                break;
                            case 22:
                                cell.SetCellValue(detail.deposit);
                                cell.CellStyle = styleMoney;
                                break;
                            case 23:
                                cell.SetCellValue(j == 0 ? detail.unit_rental : 0);
                                cell.CellStyle = styleMoney;
                                break;
                            case 24:
                                double summary = 0;
                                for (int m = 0; m < o.rentalDetails.Count; m++)
                                {
                                    if (o.rentalDetails[m].item.id == detail.id)
                                    {
                                        summary += o.rentalDetails[m].rental;
                                    }
                                }
                                cell.SetCellValue(j == 0 ? summary : 0);
                                cell.CellStyle = styleMoney;
                                break;
                            case 25:
                                cell.SetCellValue(j == 0 ? detail.reparation : 0);
                                cell.CellStyle = styleMoney;
                                break;
                            case 26:
                                cell.SetCellValue(j == 0 ? detail.overtime_charge : 0);
                                cell.CellStyle = styleMoney;
                                break;
                            case 27:
                                if (detail.pick_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.pick_date);
                                    cell.CellStyle = styleDate;
                                }

                                break;
                            case 28:
                                if (detail.pick_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.pick_date);
                                    cell.CellStyle = styleTime;
                                }
                                break;
                            case 29:
                                cell.SetCellValue(detail.pickStaffName);
                                cell.CellStyle = styleText;
                                break;
                            case 30:
                                if (detail.start_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.start_date);
                                    cell.CellStyle = styleDate;
                                }
                                break;
                            case 31:
                                if (detail.start_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.start_date);
                                    cell.CellStyle = styleTime;
                                }
                                break;
                            case 32:
                                if (detail.real_end_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.real_end_date);
                                    cell.CellStyle = styleDate;
                                }
                                break;
                            case 33:
                                if (detail.real_end_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.real_end_date);
                                    cell.CellStyle = styleTime;
                                }
                                break;
                            case 34:
                                if (detail.return_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.return_date);
                                    cell.CellStyle = styleDate;
                                }
                                break;
                            case 35:
                                if (detail.return_date == null)
                                {
                                    cell.SetCellValue(nullStr);
                                    cell.CellStyle = styleText;
                                }
                                else
                                {
                                    cell.SetCellValue((DateTime)detail.return_date);
                                    cell.CellStyle = styleTime;
                                }
                                break;
                            case 36:
                                cell.SetCellValue(detail.returnStaffName);
                                cell.CellStyle = styleText;
                                break;
                            default:
                                break;
                        }
                        if (needMerge)
                        {
                            if (o.details.Count > 1 && j == o.details.Count - 1)
                            {
                                sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(subIndex - o.details.Count + 1, subIndex, k, k));
                            }
                        }
                    }
                    for (int k = 0; k < maxPaymentCount; k++)
                    {
                        if (k < o.payments.Count)
                        {
                            OrderPayment payment = o.payments[k];
                            for (int m = 0; m < paymentHead.Length; m++)
                            {
                                int colIndex = commonHead.Length + k * paymentHead.Length + m;
                                ICell cell = dr.CreateCell(colIndex);
                                switch ((colIndex - commonHead.Length) % paymentHead.Length)
                                {
                                    case 0:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.shop.Trim());
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 1:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.pay_method.Trim());
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 2:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.wepay_trans_id != null ? payment.wepay_trans_id.Trim() : "");
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 3:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.out_trade_no != null ? payment.out_trade_no.Trim() : "");
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 4:
                                        cell.SetCellValue(j == 0 ? payment.amount : 0);
                                        cell.CellStyle = styleMoney;
                                        break;
                                    case 5:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.create_date);
                                            cell.CellStyle = styleDate;
                                        }

                                        break;
                                    case 6:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(payment.create_date);
                                            cell.CellStyle = styleTime;
                                        }

                                        break;
                                    case 7:
                                        if (j == 0)
                                        {
                                            string staffName = (payment.msa != null && payment.msa.member != null) ? payment.msa.member.real_name : "";
                                            cell.SetCellValue(staffName);
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    default:
                                        break;
                                }
                                if (o.details.Count > 1 && j == o.details.Count - 1)
                                {
                                    sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(subIndex - o.details.Count + 1, subIndex, colIndex, colIndex));
                                }
                            }
                        }
                        else
                        {
                            for (int m = 0; m < paymentHead.Length; m++)
                            {
                                int colIndex = commonHead.Length + k * paymentHead.Length + m;
                                ICell cell = dr.CreateCell(colIndex);
                                cell.SetCellValue(nullStr);
                                cell.CellStyle = styleText;
                                if (o.details.Count > 1 && j == o.details.Count - 1)
                                {
                                    sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(subIndex - o.details.Count + 1, subIndex, colIndex, colIndex));
                                }
                            }
                        }
                    }
                    for (int k = 0; k < maxRefundCount; k++)
                    {
                        if (k < o.refunds.Count)
                        {
                            OrderPaymentRefund refund = o.refunds[k];
                            for (int m = 0; m < refundHead.Length; m++)
                            {
                                int colIndex = commonHead.Length + maxPaymentCount * paymentHead.Length + k * refundHead.Length + m;
                                ICell cell = dr.CreateCell(colIndex);
                                switch ((colIndex - commonHead.Length - maxPaymentCount * paymentHead.Length) % refundHead.Length)
                                {
                                    case 0:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(refund.refund_id != null ? refund.refund_id.Trim() : "");
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 1:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(refund.out_refund_no != null ? refund.out_refund_no.Trim() : "");
                                            cell.CellStyle = styleText;
                                        }

                                        break;
                                    case 2:

                                        cell.SetCellValue(j == 0 ? refund.amount : 0);
                                        cell.CellStyle = styleMoney;
                                        break;
                                    case 3:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(refund.create_date);
                                            cell.CellStyle = styleDate;
                                        }

                                        break;
                                    case 4:
                                        if (j == 0)
                                        {
                                            cell.SetCellValue(refund.create_date);
                                            cell.CellStyle = styleTime;
                                        }

                                        break;
                                    case 5:
                                        if (j == 0)
                                        {
                                            string staffName = "";
                                            cell.SetCellValue(staffName);
                                            cell.CellStyle = styleText;
                                        }
                                        break;
                                    default:
                                        break;
                                }
                                if (o.details.Count > 1 && j == o.details.Count - 1)
                                {
                                    sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(subIndex - o.details.Count + 1, subIndex, colIndex, colIndex));
                                }
                            }
                        }
                        else
                        {
                            for (int m = 0; m < refundHead.Length; m++)
                            {
                                int colIndex = commonHead.Length + maxPaymentCount * paymentHead.Length + k * refundHead.Length + m;
                                ICell cell = dr.CreateCell(colIndex);
                                cell.SetCellValue(nullStr);
                                cell.CellStyle = styleText;
                                if (o.details.Count > 1 && j == o.details.Count - 1)
                                {
                                    sheet.AddMergedRegion(new NPOI.SS.Util.CellRangeAddress(subIndex - o.details.Count + 1, subIndex, colIndex, colIndex));
                                }
                            }
                        }
                    }
                }
            }
        }
        [HttpGet]
        public async Task ExportExcel()
        {
            List<RentOrder> rList = await GetAllFinishedRentOrder();
            int maxPaymentCount = 0;
            int maxRefundCount = 0;
            for (int i = 0; i < rList.Count; i++)
            {
                RentOrder order = rList[i];
                maxPaymentCount = Math.Max(maxPaymentCount, order.payments.Count);
                maxRefundCount = Math.Max(maxRefundCount, order.refunds.Count);
            }
            //类型：正常，招待，储值，隐匿
            string[] commonHead = new string[] { "序号", "子序号", "类型", "订单号", "门店", "业务日期", "业务时间", "结算日期", "结算时间", "总计押金", "总计租金", "总计赔偿", "总计超时",
                "总计减免", "总计实收", "总计退款", "结余", "备注","接待", "物品编号", "物品分类", "物品名称", "押金", "租金单价", "租金小计" ,  "赔偿", "超时", "发放日期", "发放时间", "发放人",
                "起租日期", "起租时间", "退租日期", "退租时间", "归还日期", "归还时间", "接收人" };
            string[] paymentHead = new string[] { "收款门店", "支付方式", "微信支付单号", "商户订单号", "金额", "收款日期", "收款时间", "收款人" };
            string[] refundHead = new string[] { "退款单号", "商户退款单号", "退款金额", "退款日期", "退款时间", "退款人" };
            XSSFWorkbook workbook = new XSSFWorkbook();
            ISheet sheet = workbook.CreateSheet("24-25租赁");
            ExportExcelCreateHead(workbook, sheet, commonHead, paymentHead, refundHead, maxPaymentCount, maxRefundCount);
            await ExportExcelInsertData(workbook, sheet, rList, commonHead, paymentHead, refundHead, maxPaymentCount, maxRefundCount);
            string filePath = $"{Environment.CurrentDirectory}" + "/rent.xlsx";
            using (var file = System.IO.File.Create(filePath))
            {
                workbook.Write(file);
            }
        }
        [HttpGet]
        public async Task<ActionResult<List<Balance>>> GetBalance(string shop, DateTime startDate, DateTime endDate, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            shop = Util.UrlDecode(shop).Replace("'", "").Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!shop.Trim().Equals("万龙") && user.member.is_admin != 1 && user.member.is_manager != 1)
            {
                return NoContent();
            }
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            var idList = await _db.idList.FromSqlRaw(" select distinct rent_list_id as id from rent_list_detail  "
                + " left join rent_list on rent_list.[id] = rent_list_id "
                + " where finish_date >= '" + startDate.ToShortDateString() + "' "
                + " and finish_date <= '" + endDate.AddDays(1).ToShortDateString() + "' and shop like '" + shop + "%'  "
                + " and finish_date is not null and closed = 0 "
                )
                .AsNoTracking().ToListAsync();
            List<Balance> bList = new List<Balance>();
            for (int i = 0; i < idList.Count; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(idList[i].id, sessionKey, false)).Result).Value;
                if (order.totalDepositPaidAmount > 0)
                {
                    continue;
                }
                if (!order.status.Trim().Equals("已完成"))
                {
                    continue;
                }
                if (order.order == null)
                {
                    continue;
                }
                double totalPayment = 0;
                double totalRefund = 0;
                for (int j = 0; order.order != null && j < order.order.paymentList.Count; j++)
                {
                    OrderPayment payment = order.order.payments[j];
                    if (payment.status.Equals("支付成功") && !payment.pay_method.Equals("储值支付"))
                    {
                        totalPayment += order.order.payments[j].amount;
                    }
                }
                for (int j = 0; order.refunds != null && j < order.refunds.Count; j++)
                {
                    if (!order.refunds[j].refund_id.Trim().Equals("") || order.refunds[j].state == 1)
                    {
                        totalRefund += order.refunds[j].amount;
                    }
                }
                double totalReparation = 0;
                double totalRental = 0;
                for (int j = 0; j < order.details.Count; j++)
                {
                    totalReparation += order.details[j].reparation;
                    RentOrderDetail detail = order.details[j];
                    double subRental = Math.Round(detail.suggestRental, 2) - Math.Round(detail.rental_ticket_discount, 2)
                        - Math.Round(detail.rental_discount, 2) + Math.Round(detail.overtime_charge, 2);
                    totalRental += subRental;
                }

                Balance b = new Balance()
                {
                    id = order.id,
                    shop = order.shop,
                    name = order.real_name.Trim(),
                    cell = order.cell_number.Trim(),
                    settleDate = order.finish_date,
                    deposit = totalPayment,
                    refund = totalRefund,
                    earn = totalPayment - totalRefund,
                    reparation = totalReparation,
                    staff = order.staff_name,
                    payMethod = order.order.pay_method.Trim(),
                    rental = totalRental
                };
                try
                {
                    if (b.settleDate >= startDate && ((DateTime)b.settleDate).Date <= endDate.Date)
                    {
                        bList.Add(b);
                    }
                }
                catch
                {

                }

            }
            return Ok(bList.OrderByDescending(b => b.id).ToList());
        }
        [HttpGet("{cell}")]
        public async Task<ActionResult<RentOrder[]>> GetRentOrderListByCell(string cell, string sessionKey, string status = "", string shop = "")
        {
            cell = cell.Trim();
            if (cell.Length < 4)
            {
                return BadRequest();
            }
            if (cell.Length > 4)
            {
                RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(int.Parse(cell), sessionKey, false)).Result).Value;
                return Ok(new RentOrder[] { rentOrder });
            }
            shop = Util.UrlDecode(shop).Trim();
            status = Util.UrlDecode(status).Trim();
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            int orderId = 0;
            if (cell.Trim().Length == 4)
            {
                try
                {
                    orderId = int.Parse(cell);
                }
                catch
                {

                }
            }
            var orderListTemp = await _db.RentOrder
                .Where(o => ((o.cell_number.EndsWith(cell) || o.id == orderId) && (shop.Equals("") || o.shop.Trim().Equals(shop)))
                && o.create_date.Date > DateTime.Parse("2024-10-15"))
                .OrderByDescending(o => o.id).ToListAsync();
            if (orderListTemp == null || orderListTemp.Count <= 0)
            {
                return NotFound();
            }
            List<RentOrder> orderList = new List<RentOrder>();
            for (int i = 0; i < orderListTemp.Count; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(orderListTemp[i].id, sessionKey, false)).Result).Value;
                if (status.Equals("") || order.status.Trim().Equals(status))
                {
                    orderList.Add(order);
                }
            }
            return Ok(orderList.ToArray<RentOrder>());
        }
        [NonAction]
        public async Task RestoreStaffInfo(RentOrder order)
        {
            var receptList = await _db.recept.Where(r => r.submit_return_id == order.id)
                .AsNoTracking().ToListAsync();
            if (receptList != null && receptList.Count > 0)
            {
                order.staff_open_id = receptList[0].update_staff.Trim();
                Member? staffUser = await _memberHelper.GetWholeMemberByNum(order.staff_open_id, "wechat_mini_openid");
                order.staff_name = staffUser == null ? "" : staffUser.real_name;
                _db.RentOrder.Entry(order);
                await _db.SaveChangesAsync();
            }
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrder>> GetRentOrder(int id, string sessionKey, bool needAuth = true)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            List<RentOrder> rentOrderList = await _db.RentOrder
                .Include(r => r.details.OrderBy(d => d.package_code).OrderBy(d => d.id))
                    .ThenInclude(d => d.log)
                .Include(r => r.order)
                    .ThenInclude(o => o.paymentList.Where(p => p.status.Trim().Equals("支付成功")).OrderByDescending(p => p.id))
                        .ThenInclude(p => p.refunds.Where(r => (r.state == 1 || !r.refund_id.Trim().Equals(""))).OrderByDescending(r => r.id))
                .Include(r => r.additionalPayments)
                    .ThenInclude(a => a.order)
                        .ThenInclude(o => o.paymentList.Where(p => p.status.Equals("支付成功")).OrderByDescending(p => p.id))
                            .ThenInclude(p => p.refunds.Where(r => r.state == 1).OrderByDescending(r => r.id))
                .Include(r => r.rewards.OrderByDescending(r => r.id))
                    .ThenInclude(r => r.rentRewardRefunds.OrderByDescending(r => r.id))
                        .ThenInclude(r => r.refund)
                .Where(r => r.id == id).ToListAsync();
            if (rentOrderList.Count == 0)
            {
                rentOrderList = await _db.RentOrder
                .Include(r => r.details)
                    .ThenInclude(d => d.log)
                .Where(r => r.id == id).ToListAsync();
            }
            if (rentOrderList.Count == 0)
            {
                return NotFound();
            }
            RentOrder rentOrder = rentOrderList[0];
            if (needAuth)
            {
                if (rentOrder == null)
                {
                    return NotFound();
                }
                if (rentOrder.staff_open_id.Trim().Equals("") || rentOrder.staff_name == null || rentOrder.staff_name.Trim().Equals(""))
                {
                    try
                    {
                        await RestoreStaffInfo(rentOrder);
                    }
                    catch
                    {

                    }
                }
            }
            if (rentOrder.order != null)
            {
                List<MemberSocialAccount> msaList = await _db.memberSocialAccount
                    .Where(m => (m.num.Trim().Equals(rentOrder.staff_open_id) && m.type.Trim().Equals("wechat_mini_openid")))
                    .Include(m => m.member).ToListAsync();
                if (msaList != null && msaList.Count > 0)
                {
                    //rentOrder.order.msa = msaList[0];
                }
                for (int i = 0; i < rentOrder.refunds.Count; i++)
                {
                    OrderPaymentRefund r = rentOrder.refunds[i];
                    msaList = await _db.memberSocialAccount
                        .Where(m => (m.num.Trim().Equals(r.oper) && m.type.Trim().Equals("wechat_mini_openid")))
                        .Include(m => m.member).ToListAsync();
                    if (msaList != null && msaList.Count > 0)
                    {
                        //r.msa = msaList[0];
                    }
                }
            }
            bool allReturned = true;
            DateTime returnTime = rentOrder.create_date;
            for (int i = 0; i < rentOrder.details.Count; i++)
            {
                DateTime endDate = DateTime.Now;
                RentOrderDetail detail = rentOrder.details[i];
                if (detail.real_end_date != null)
                {
                    endDate = (DateTime)detail.real_end_date;
                }
                DateTime endTime = DateTime.Now;
                if (detail.real_end_date != null)
                {
                    endTime = (DateTime)detail.real_end_date;
                }

                if (rentOrder.start_date.Hour >= 16 && rentOrder.start_date.Date == endTime.Date)
                {
                    detail.overTime = false;
                }
                else if (endTime.Hour >= 18)
                {
                    detail.overTime = true;
                }
                else
                {
                    detail.overTime = false;

                }
                if (!detail.rentStatus.Trim().Equals("已归还"))
                {
                    allReturned = false;
                }
                else
                {
                    if (detail.real_end_date != null)
                    {
                        returnTime = detail.real_end_date > returnTime ? (DateTime)detail.real_end_date : returnTime;
                    }
                }
                switch (rentOrder.shop.Trim())
                {
                    case "南山":
                        TimeSpan ts = endDate - rentOrder.start_date;
                        detail._suggestRental = detail.unit_rental * (ts.Days + 1);
                        detail._timeLength = (ts.Days + 1).ToString() + "天";
                        break;
                    default:

                        if (rentOrder.start_date.Date == endDate.Date && rentOrder.start_date.Hour >= 16)
                        {
                            detail._suggestRental = detail.unit_rental;
                            detail._timeLength = "夜场";
                        }
                        else
                        {
                            if (detail.start_date == null)
                            {
                                detail._timeLength = "--";
                            }
                            else
                            {
                                TimeSpan ts1 = endDate.Date - ((DateTime)detail.start_date).Date;
                                int days = ts1.Days;
                                days++;
                                detail._suggestRental = detail.unit_rental * days;
                                detail._timeLength = days.ToString() + "天";
                            }

                        }
                        break;
                }
            }

            if (allReturned && rentOrder.order != null && !rentOrder.order.pay_method.Trim().Equals("微信支付")
                && rentOrder.end_date == null)
            {
                rentOrder.end_date = returnTime;
                _db.RentOrder.Entry(rentOrder).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            if (rentOrder.staff_name.Trim().Equals(""))
            {
                rentOrder.staff_name = rentOrder.order == null ? "" : rentOrder.order.staffName.Trim();
            }

            if (rentOrder.staff_name.Trim().Equals(""))
            {
                if (rentOrder.recept != null && rentOrder.recept.Count > 0)
                {

                    rentOrder.staff_name = rentOrder.recept[0].update_staff_name.Trim().Equals("") ?
                        rentOrder.recept[0].recept_staff_name : rentOrder.recept[0].update_staff_name.Trim();
                    if (rentOrder.staff_name.Trim().Equals(""))
                    {
                        try
                        {
                            string staffOpenId = rentOrder.recept[0].update_staff.Trim().Equals("") ?
                                rentOrder.recept[0].recept_staff.Trim() : rentOrder.recept[0].update_staff.Trim();
                            //MiniAppUser? staffUser = await _db.MiniAppUsers.FindAsync(staffOpenId.Trim());
                            Member? staffUser = await _memberHelper.GetWholeMemberByNum(staffOpenId.Trim(), "wechat_mini_openid");
                            if (staffUser != null)
                            {
                                rentOrder.staff_name = staffUser.real_name.Trim();
                            }
                        }
                        catch
                        {

                        }
                    }
                }

            }


            if (rentOrder.pay_option.Trim().Equals("招待"))
            {
                rentOrder.backColor = "yellow";
            }
            if (rentOrder.order != null)
            {
                if (rentOrder.order.pay_state == 0)
                {
                    rentOrder.backColor = "red";
                    if (rentOrder.status.Trim().Equals("已关闭"))
                    {
                        rentOrder.backColor = "";
                    }
                }

                if (!rentOrder.order.pay_method.Trim().Equals("微信支付") && rentOrder.status.Equals("全部归还"))
                {
                    rentOrder.textColor = "red";
                }
            }
            else
            {
                if (rentOrder.pay_option.Trim().Equals("招待"))
                {
                    rentOrder.backColor = "yellow";
                }
                else
                {
                    rentOrder.backColor = "pink";
                }

            }

            if (rentOrder.status.Equals("已退款") || rentOrder.status.Equals("已完成"))
            {
                rentOrder.textColor = "red";
            }
            if (rentOrder.status.Trim().Equals("已关闭"))
            {
                rentOrder.textColor = "#C0C0C0";
            }
            for (int i = 0; rentOrder.additionalPayments != null
                && i < rentOrder.additionalPayments.Count; i++)
            {
                RentAdditionalPayment p = rentOrder.additionalPayments[i];
                List<MemberSocialAccount> msaL = await _db.memberSocialAccount
                    .Where(m => m.type.Trim().Equals("wechat_mini_openid") && m.num.Trim().Equals(p.staff_open_id.Trim()))
                    .Include(m => m.member).AsNoTracking().ToListAsync();
                if (msaL != null && msaL.Count > 0)
                {
                    p.staffMember = msaL[0].member;
                }
            }
            var ret = Ok(rentOrder);
            return ret;
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrderDetailLog>> SetDetailLog(int id, string status,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            status = Util.UrlDecode(status);
            RentOrderDetail detail = await _db.RentOrderDetail.FindAsync(id);
            switch (status)
            {
                case "已发放":
                    if (detail.pick_date == null)
                    {
                        detail.pick_date = DateTime.Now;
                    }
                    break;
                case "已归还":
                    if (detail.return_date == null)
                    {
                        detail.return_date = DateTime.Now;
                    }
                    break;
                default:
                    break;
            }

            RentOrderDetailLog log = new RentOrderDetailLog()
            {
                id = 0,
                detail_id = id,
                status = status,
                staff_open_id = user.miniAppOpenId,
                prev_value = detail.rent_status == null ? "" : detail.rent_status.Trim(),
                create_date = DateTime.Now
            };
            detail.rent_status = status.Trim();
            detail.update_date = DateTime.Now;
            _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
            await _db.rentOrderDetailLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(log);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrderDetail>> SetUnReturn(int id, string sessionKey)
        {
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetail detail = await _db.RentOrderDetail.FindAsync(id);
            detail.real_end_date = null;
            _db.Entry(detail).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            await SetDetailLog(id, "已发放", sessionKey);
            detail.log = await _db.rentOrderDetailLog.Where(l => l.detail_id == detail.id)
                .OrderByDescending(l => l.id).AsNoTracking().ToListAsync();
            return Ok(detail);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrderDetail>> SetReturn(int id, float rental,
            double reparation, DateTime returnDate, string memo, string sessionKey, double overTimeCharge = 0)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            memo = Util.UrlDecode(memo);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetail detail = await _db.RentOrderDetail.FindAsync(id);
            detail.real_end_date = returnDate;
            detail.real_rental = rental;
            detail.reparation = reparation;
            detail.memo = memo.Trim();
            detail.overtime_charge = overTimeCharge;
            detail.return_staff = user.miniAppOpenId.Trim();
            _db.Entry(detail).State = EntityState.Modified;
            await _db.SaveChangesAsync();


            await SetDetailLog(id, "已归还", sessionKey);
            detail.log = await _db.rentOrderDetailLog.Where(l => l.detail_id == detail.id)
                .OrderByDescending(l => l.id).ToListAsync();


            bool allReturned = true;

            double rentalTotal = 0;

            RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder((int)detail.rent_list_id, sessionKey, false)).Result).Value;

            for (int i = 0; i < rentOrder.details.Count; i++)
            {
                RentOrderDetail item = rentOrder.details[i];
                rentalTotal = rentalTotal + item.real_rental + item.overtime_charge + item.reparation;
                if (detail.status.Trim().Equals("未归还"))
                {
                    allReturned = false;
                    //break;
                }
            }
            if (allReturned && Math.Round(rentalTotal, 2) >= Math.Round(rentOrder.deposit_final, 2))
            {
                rentOrder.end_date = DateTime.Now;
                _db.Entry(rentOrder);
                await _db.SaveChangesAsync();
            }
            return Ok(detail);
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrderDetail>> SetPick(int id,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetail detail = await _db.RentOrderDetail.FindAsync(id);

            RentOrderDetailLog log = new RentOrderDetailLog()
            {
                id = 0,
                detail_id = detail.id,
                status = RentOrderDetail.RentStatus.已发放.ToString(),
                prev_value = detail.rent_status.Trim(),
                staff_open_id = user.miniAppOpenId.Trim(),
                create_date = DateTime.Now
            };
            await _db.rentOrderDetailLog.AddAsync(log);
            detail.rent_status = RentOrderDetail.RentStatus.已发放.ToString();
            detail.update_date = DateTime.Now;
            _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(detail);
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrder>> SetPaidManual(int id, string payMethod, string sessionKey)
        {
            RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(id, sessionKey, false)).Result).Value;
            sessionKey = Util.UrlDecode(sessionKey);
            payMethod = Util.UrlDecode(payMethod);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            if (rentOrder == null || rentOrder.order == null)
            {
                return NotFound();
            }
            if (rentOrder.order.payments == null || rentOrder.order.paymentList.Count == 0)
            {
                OrderPayment payment = new OrderPayment()
                {
                    id = 0,
                    pay_method = payMethod,
                    amount = rentOrder.order.final_price,
                    staff_open_id = user.miniAppOpenId,
                    order_id = rentOrder.order.id
                };
                await _db.OrderPayment.AddAsync(payment);
            }
            OrderOnline order = await _db.OrderOnlines.FindAsync(rentOrder.order_id);
            order.pay_method = payMethod;
            _db.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return await SetPaid(id, sessionKey);

        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrder>> SetPaid(int id, string sessionKey)
        {
            RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(id, sessionKey, false)).Result).Value;
            sessionKey = Util.UrlDecode(sessionKey);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }

            if (rentOrder == null || rentOrder.order == null
                || rentOrder.order.payments == null || rentOrder.order.paymentList.Count <= 0)
            {
                return NotFound();
            }
            OrderPayment payment = rentOrder.order.payments[0];
            OrderOnline order = rentOrder.order;
            payment.status = "支付成功";
            order.pay_state = 1;
            order.pay_time = DateTime.Now;
            _db.Entry(payment).State = EntityState.Modified;
            _db.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(rentOrder);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrder>> Bind(int id, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(id, sessionKey, false)).Result).Value;
            if (rentOrder == null)
            {
                return NotFound();
            }
            if (rentOrder.open_id.Trim().Equals(""))
            {
                rentOrder.open_id = user.miniAppOpenId;
                _db.Entry(rentOrder).State = EntityState.Modified;
            }
            if (rentOrder.order != null && rentOrder.open_id.Trim().Equals(""))
            {
                OrderOnline order = rentOrder.order;
                order.open_id = user.miniAppOpenId.Trim();
                _db.Entry(order).State = EntityState.Modified;
                if (order.payments != null && order.paymentList.Count > 0)
                {
                    OrderPayment pay = order.payments[0];
                    if (pay.open_id.Trim().Equals(""))
                    {
                        pay.open_id = user.miniAppOpenId.Trim();
                        _db.Entry(pay).State = EntityState.Modified;
                    }

                }
            }
            await _db.SaveChangesAsync();
            return Ok(rentOrder);
        }


        [HttpGet]
        public async Task<ActionResult<RentOrderCollection>> GetUnSettledOrderBefore(DateTime date, string sessionKey, string shop = "")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = Util.UrlDecode(shop);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }

            var rentOrderList = await _db.RentOrder.FromSqlRaw(" select  * from rent_list  "
                + " where create_date < '" + date.ToShortDateString() + "' and create_date > '" + startDate.ToShortDateString() + "' "
                + " and exists ( select 'a' from rent_list_detail  where rent_list_detail.rent_list_id = rent_list.id and "
                + " (real_end_date is null or real_end_date >= '" + date.ToShortDateString() + "' )) "
                + (shop.Trim().Equals("") ? " " : " and shop = '" + shop.Replace("'", "").Trim()
                + "' and closed = 0  and (finish_date >  '" + date.ToShortDateString() + "' or finish_date is null) "
                //+ " and [id] = 6290 "
                ))
                .ToListAsync();

            RentOrder[] orderArr = new RentOrder[rentOrderList.Count];
            double totalDeposit = 0;
            double totalRental = 0;
            List<RentOrder> list = new List<RentOrder>();

            for (int i = 0; i < orderArr.Length; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderList[i].id, sessionKey, false)).Result).Value;
                if (order.status.Equals("已付押金") || order.status.Equals("已退款"))
                {
                    list.Add(order);
                    //list.Append(order);
                }
                else
                {
                    Console.WriteLine(order.id.ToString() + " " + order.status);
                    continue;
                }

                totalDeposit += order.GetChargedDeposit(date);
                double subTotalRental = 0;
                for (int j = 0; j < order.rentalDetails.Count; j++)
                {
                    SnowmeetApi.Models.Rent.RentalDetail detail = order.rentalDetails[j];
                    if (detail.date.Date < date.Date)
                    {
                        subTotalRental = subTotalRental + detail.rental;
                    }

                }
                totalRental = totalRental + subTotalRental;
            }

            RentOrderCollection sum = new RentOrderCollection();
            sum.date = date.Date;
            sum.type = "当日前未完结";
            sum.count = list.Count;
            sum.unRefundDeposit = totalDeposit;
            sum.unSettledRental = totalRental;
            sum.orders = list.ToArray();
            return Ok(sum);
        }

        [HttpGet]
        public async Task<ActionResult<RentOrderCollection>> GetCurrentSameDaySettled(DateTime date, string sessionKey, string shop = "")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = Util.UrlDecode(shop);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            var rentOrderList = await _db.RentOrder
                .Where(r => (r.create_date.Date == date.Date && r.create_date >= startDate
                    && ((DateTime)r.end_date).Date == date.Date
                    && r.order_id != 0 && (shop.Trim().Equals("") || shop.Trim().Equals(r.shop.Trim()))))
                .Join(_db.OrderOnlines, r => r.order_id, o => o.id,
                    (r, o) => new { r.id, r.start_date, r.end_date, o.pay_state, o.final_price, r.deposit_final, r.refund })
                .Where(o => o.pay_state == 1)
                .ToListAsync();

            double totalDeposit = 0;
            double totalRental = 0;
            List<RentOrder> orderArr = new List<RentOrder>();
            //RentOrder[] orderArr = new RentOrder[rentOrderList.Count];
            for (int i = 0; i < rentOrderList.Count; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderList[i].id, sessionKey, false)).Result).Value;
                //orderArr[i] = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderList[i].id, sessionKey)).Result).Value;
                if (!order.status.Trim().Equals("已退款")
                    && !order.status.Trim().Equals("全部归还")
                    && !order.status.Trim().Equals("已完成"))
                {
                    continue;

                }
                orderArr.Add(order);
                totalDeposit = order.GetChargedDeposit(date.AddDays(1)) + totalDeposit;
                double subTotalRental = 0;
                for (int j = 0; j < order.rentalDetails.Count; j++)
                {
                    SnowmeetApi.Models.Rent.RentalDetail detail = order.rentalDetails[j];
                    subTotalRental = subTotalRental + detail.rental;
                }
                totalRental = totalRental + subTotalRental;
            }
            RentOrderCollection sum = new RentOrderCollection();
            sum.date = date.Date;
            sum.type = "日租日结";
            sum.totalDeposit = totalDeposit;
            sum.totalRental = totalRental;
            sum.orders = orderArr.ToArray<RentOrder>();
            sum.count = sum.orders.Length;
            return Ok(sum);
        }

        [HttpGet]
        public async Task<ActionResult<RentOrderCollection>> GetCurrentDayPlaced(DateTime date, string sessionKey, string shop = "")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = Util.UrlDecode(shop).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            var rentOrderList = await _db.RentOrder
                .Where(r => (r.create_date.Date == date.Date && r.create_date >= startDate
                && (shop.Equals("") || shop.Equals(r.shop.Trim()))))
                .Join(_db.OrderOnlines, r => r.order_id, o => o.id,
                    (r, o) => new { r.id, r.start_date, r.end_date, o.pay_state, o.final_price, r.deposit_final, r.refund })
                .Where(o => o.pay_state == 1)
                .ToListAsync();

            double totalDeposit = 0;
            double totalRental = 0;
            RentOrder[] orderArr = new RentOrder[rentOrderList.Count];
            for (int i = 0; i < orderArr.Length; i++)
            {
                orderArr[i] = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderList[i].id, sessionKey, false)).Result).Value;
                totalDeposit = orderArr[i].GetChargedDeposit(date.AddDays(1)) + totalDeposit;
                double subTotalRental = 0;
                for (int j = 0; j < orderArr[i].rentalDetails.Count; j++)
                {
                    SnowmeetApi.Models.Rent.RentalDetail detail = orderArr[i].rentalDetails[j];
                    if (detail.date.Date <= date.Date)
                    {
                        subTotalRental = subTotalRental + detail.rental;
                    }
                }
                totalRental = totalRental + subTotalRental;
            }
            RentOrderCollection sum = new RentOrderCollection();
            sum.date = date.Date;
            sum.type = "当日新订单";
            sum.totalDeposit = totalDeposit;
            sum.totalRental = totalRental;
            sum.orders = orderArr;
            return Ok(sum);
        }

        [HttpGet]
        public async Task<ActionResult<RentOrderCollection>> GetCurrentDaySettledPlacedBefore(DateTime date, string sessionKey, string shop = "")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = Util.UrlDecode(shop).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            var rentOrderList = await _db.RentOrder
                .Where(r => ((shop.Equals("") || shop.Equals(r.shop.Trim()))
                    && r.finish_date != null && ((DateTime)r.finish_date).Date == date.Date)
                    && r.create_date.Date < date.Date)
                .Join(_db.OrderOnlines, r => r.order_id, o => o.id,
                    (r, o) => new { r.id, r.start_date, r.finish_date, o.pay_state, o.final_price, r.deposit_final, r.refund })
                .Where(o => o.pay_state == 1)
                .ToListAsync();

            double totalDeposit = 0;
            double totalRental = 0;
            List<RentOrder> orderArr = new List<RentOrder>();

            for (int i = 0; i < rentOrderList.Count; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderList[i].id, sessionKey, false)).Result).Value;
                if (!order.status.Trim().Equals("已退款")
                    && !order.status.Trim().Equals("全部归还")
                    && !order.status.Trim().Equals("已完成"))
                {
                    continue;

                }
                orderArr.Add(order);
                totalDeposit = order.totalCharge + totalDeposit;
                double subTotalRental = 0;
                for (int j = 0; j < order.rentalDetails.Count; j++)
                {
                    SnowmeetApi.Models.Rent.RentalDetail detail = order.rentalDetails[j];
                    if (detail.date.Date <= date.Date)
                    {
                        subTotalRental = subTotalRental + detail.rental;
                    }
                }
                totalRental = totalRental + subTotalRental;
            }
            RentOrderCollection sum = new RentOrderCollection();
            sum.date = date.Date;
            sum.type = "当日新订单";
            sum.totalDeposit = totalDeposit;
            sum.totalRental = totalRental;
            sum.orders = orderArr.ToArray<RentOrder>();
            return Ok(sum);
        }

        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrderDetail>> ModItemInfo(int id, float rental,
            double reparation, string memo, double overTimeCharge, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            memo = Util.UrlDecode(memo);
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetail detail = await _db.RentOrderDetail.FindAsync(id);
            //detail.real_end_date = returnDate;
            detail.real_rental = rental;
            detail.reparation = reparation;
            detail.memo = memo.Trim();
            detail.overtime_charge = overTimeCharge;
            _db.Entry(detail).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(detail);
        }
        [HttpGet]
        public async Task<ActionResult<List<string>>> GetClassList()
        {
            List<string> list = new List<string>();
            list.Add("双板");
            list.Add("双板鞋");
            list.Add("雪杖");
            list.Add("单板");
            list.Add("单板鞋");
            list.Add("头盔");
            list.Add("雪镜");
            list.Add("雪服");
            list.Add("雪裤");
            list.Add("连体雪服");
            list.Add("手套");
            list.Add("护具");
            list.Add("电加热马甲");
            list.Add("运动相机");
            list.Add("无人机");
            list.Add("对讲机");
            var oriList = await _db.RentItem.Select(r => r.@class)
                .AsNoTracking().Distinct().ToListAsync();
            foreach (var ori in oriList)
            {
                bool exists = false;
                foreach (var l in list)
                {
                    if (ori.ToString().Equals(l.ToString()))
                    {
                        exists = true;
                        break;
                    }
                }
                if (!exists && !ori.ToString().Equals("其他")
                    && ori.ToString().IndexOf("电子") < 0
                    && ori.ToString().IndexOf("雪服上衣") < 0)
                {
                    list.Add(ori.ToString());
                }
            }
            list.Add("其他");
            return Ok(list);
        }
        [HttpGet]
        public async Task<ActionResult<IEnumerable<SnowmeetApi.Models.Rent.RentalDetail>>> GetRentDetailReport(DateTime start, DateTime end, string sessionKey)
        {
            ArrayList details = new ArrayList();
            RentOrderCollection beforeOrders = (RentOrderCollection)((OkObjectResult)(await GetUnSettledOrderBefore(start, sessionKey)).Result).Value;
            for (int i = 0; i < beforeOrders.orders.Length; i++)
            {
                RentOrder order = beforeOrders.orders[i];
                for (int j = 0; j < order.rentalDetails.Count; j++)
                {
                    if (order.rentalDetails[j].date >= start.Date && order.rentalDetails[j].date <= end.Date)
                    {
                        SnowmeetApi.Models.Rent.RentalDetail dtl = order.rentalDetails[j];
                        dtl._name = order.real_name;
                        dtl._cell = order.cell_number;
                        dtl._shop = order.shop.Trim();
                        dtl._staff = order.staff_name.Trim();
                        details.Add(dtl);
                    }
                }
            }
            var rentOrderIdList = await _db.RentOrder
                .Where(r => (r.create_date.Date >= start.Date && r.create_date.Date <= end.Date))
                .Join(_db.OrderOnlines, r => r.order_id, o => o.id,
                    (r, o) => new { r.id, r.start_date, r.end_date, o.pay_state, o.final_price, r.deposit_final, r.refund, r.staff_name })
                .Where(o => o.pay_state == 1).ToListAsync();
            for (int i = 0; i < rentOrderIdList.Count; i++)
            {
                RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderIdList[i].id, sessionKey, false)).Result).Value;
                for (int j = 0; j < order.rentalDetails.Count; j++)
                {
                    DateTime rentDate = order.rentalDetails[j].date;
                    if (rentDate.Date >= start && rentDate.Date <= end)
                    {
                        SnowmeetApi.Models.Rent.RentalDetail dtl = order.rentalDetails[j];
                        dtl._name = order.real_name;
                        dtl._cell = order.cell_number;
                        dtl._shop = order.shop.Trim();
                        dtl._staff = order.staff_name.Trim();
                        details.Add(dtl);
                    }
                }
            }
            SnowmeetApi.Models.Rent.RentalDetail[] detailArr = new SnowmeetApi.Models.Rent.RentalDetail[details.Count];
            for (int i = 0; i < detailArr.Length; i++)
            {
                var dtl = details[i];
                detailArr[i] = (SnowmeetApi.Models.Rent.RentalDetail)dtl;
            }
            return Ok(detailArr);
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<RentOrder>> SetMemo(int orderId, string memo, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            memo = Util.UrlDecode(memo).Trim();
            RentOrder? order = await _db.RentOrder.FindAsync(orderId);
            if (order == null)
            {
                return BadRequest();
            }
            string prevMemo = order.memo.Trim();
            order.memo = memo;
            _db.RentOrder.Entry(order).State = EntityState.Modified;
            RentOrderLog log = new RentOrderLog()
            {
                id = 0,
                rent_list_id = order.id,
                memo = "修改备注",
                field_name = "memo",
                prev_value = prevMemo.Trim(),
                oper_member_id = user.member.id
            };
            await _db.rentOrderLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(order);
        }
        [HttpPost]
        public async Task<ActionResult<RentOrderDetail>> AppendDetail(string sessionKey, RentOrderDetail detail)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            switch (detail.deposit_type.Trim())
            {
                case "立即租赁":
                    detail.start_date = DateTime.Now;
                    detail.pick_date = DateTime.Now;
                    detail.rent_status = RentOrderDetail.RentStatus.已发放.ToString();
                    break;
                case "延时租赁":
                    detail.pick_date = DateTime.Now;
                    detail.start_date = ((DateTime)detail.pick_date).Date.AddDays(1);
                    detail.rent_status = RentOrderDetail.RentStatus.已发放.ToString();
                    break;
                case "先租后取":
                    detail.pick_date = null;
                    detail.start_date = DateTime.Now;
                    detail.rent_status = RentOrderDetail.RentStatus.未领取.ToString();
                    break;
                case "预约租赁":
                    detail.pick_date = null;
                    detail.start_date = null;
                    detail.rent_status = RentOrderDetail.RentStatus.未领取.ToString();
                    break;
                default:
                    break;
            }
            detail.memo = DateTime.Now.ToString() + " " + user.miniAppUser.real_name + " 追加";
            detail.rent_staff = user.miniAppOpenId.Trim();
            await _db.RentOrderDetail.AddAsync(detail);
            await _db.SaveChangesAsync();
            return Ok(detail);
        }
        [HttpPost]
        public async Task<ActionResult<SnowmeetApi.Models.Rent.RentalDetail>> UpdateDetail([FromQuery] string sessionKey, [FromBody] RentOrderDetail detail)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetailLog log = new RentOrderDetailLog()
            {
                id = 0,
                detail_id = detail.id,
                status = "修改",
                staff_open_id = user.miniAppOpenId.Trim(),
                create_date = DateTime.Now
            };
            RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder((int)detail.rent_list_id, sessionKey, false)).Result).Value;
            for (int i = 0; i < order.details.Count; i++)
            {
                if (order.details[i].id == detail.id)
                {
                    if (order.details[i].start_date != null && order.details[i].start_date != detail.start_date)
                    {
                        log.status = "修改起租时间";
                        log.prev_value = order.details[i].start_date.ToString();
                    }
                    if (order.details[i].real_end_date != null && order.details[i].real_end_date != detail.real_end_date)
                    {
                        log.status = "修改退租时间";
                        log.prev_value = order.details[i].start_date.ToString();
                    }
                    if (order.details[i].pick_date != null && order.details[i].pick_date != detail.pick_date)
                    {
                        log.status = "修改发放时间";
                        log.prev_value = order.details[i].pick_date.ToString();
                    }
                    if (order.details[i].return_date != null && order.details[i].return_date != detail.return_date)
                    {
                        log.status = "修改归还时间";
                        log.prev_value = order.details[i].return_date.ToString();
                    }
                }
                _db.RentOrderDetail.Entry(order.details[i]).State = EntityState.Detached;
            }
            _db.RentOrder.Entry(order).State = EntityState.Detached;
            await _db.SaveChangesAsync();
            detail.rental_count = order.rentalDetails.Count;
            detail.update_date = DateTime.Now;
            _db.RentOrderDetail.Entry(detail).State = EntityState.Modified;
            _db.RentOrder.Entry(order).State = EntityState.Modified;

            await _db.rentOrderDetailLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(detail);
        }
        [HttpGet("{detailId}")]
        public async Task<ActionResult<RentOrderDetail>> ReserveMore(int detailId, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderDetail item = await _db.RentOrderDetail.FindAsync(detailId);
            item.id = 0;
            item.real_end_date = null;
            item.start_date = DateTime.Now.Date.AddDays(1);
            item.reparation = 0;
            item.overtime_charge = 0;
            item.deposit_type = "预约租赁";
            await _db.AddAsync(item);
            await _db.SaveChangesAsync();
            return Ok(item);
        }
        [HttpGet("{id}")]
        public async Task<ActionResult<RentOrder>> SetClose(int id, string sessionKey)
        {
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            var result = (await GetRentOrder(id, sessionKey, false)).Result;
            if (!result.GetType().Name.Trim().Equals("OkObjectResult"))
            {
                return NotFound();
            }
            RentOrder order = (RentOrder)((OkObjectResult)result).Value;
            if (order.status.Trim().Equals("未支付"))
            {
                order.closed = 1;
                _db.Entry(order).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            return Ok(order);
        }
        [NonAction]
        public async Task<UnicUser> GetUser(string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await UnicUser.GetUnicUserAsync(sessionKey, _db);
            return user;
        }
        [HttpGet]
        public async Task<ActionResult<List<RentOrder>>> GetUnReturnedItems(string sessionKey, string shop)
        {
            sessionKey = Util.UrlDecode(sessionKey);
            shop = Util.UrlDecode(shop);
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            List<RentOrder> list = await GetUnReturnedItems(shop);
            return Ok(list);
        }
        [NonAction]
        public async Task<List<RentOrder>> GetUnReturnedItems(string shop = "")
        {
            var rentItemList = await _db.RentOrderDetail
                .FromSqlRaw(" select * from rent_list_detail  "
                + "  where  datepart(hh,rent_list_detail.start_date) <> 0 and  "
                + " datepart(mi,rent_list_detail.start_date) <> 0 "
                + " and datepart(s,rent_list_detail.start_date) <> 0 "
                + " and real_end_date is null order by [id] desc ")
                .AsNoTracking().ToListAsync();
            List<RentOrder> ret = new List<RentOrder>();
            for (int i = 0; i < rentItemList.Count; i++)
            {
                RentOrderDetail item = rentItemList[i];
                if (!item.status.Trim().Equals("已发放"))
                {
                    continue;
                }
                var rL = await _db.RentOrder.Where(r => r.id == item.rent_list_id)
                    .AsNoTracking().ToListAsync();
                if (rL == null || rL.Count == 0)
                {
                    continue;
                }
                RentOrder rentOrder = rL[0];
                if (rentOrder == null)
                {
                    continue;
                }
                if (rentOrder.order_id > 0)
                {
                    rentOrder.order = await _db.OrderOnlines.FindAsync(rentOrder.order_id);
                    rentOrder.order.paymentList = await _db.OrderPayment
                        .Where(p => p.order_id == rentOrder.order_id).ToListAsync();
                    rentOrder.order.refunds = await _db.orderPaymentRefund
                        .Where(r => r.order_id == rentOrder.order_id).ToListAsync();

                }
                rentOrder.details = (new RentOrderDetail[] { item }).ToList();
                if (!rentOrder.status.Equals("已关闭")
                    && !rentOrder.status.Equals("未支付")
                    && !rentOrder.status.Equals("已退款")
                    && !rentOrder.status.Equals("全部归还"))
                {
                    if (shop.Trim().Equals("") || rentOrder.shop.Trim().Equals(shop))
                    {

                        ret.Add(rentOrder);
                    }
                }
            }
            return ret;
        }
        [HttpGet]
        public async Task<ActionResult<RentOrderList>> GetRentOrderList(DateTime startDate, DateTime endDate, string sessionKey)
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (user.member.is_admin != 1 && user.member.is_manager != 1)
            {
                return NoContent();
            }
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrderList list = new RentOrderList();
            list.items = new List<RentOrderList.ListItem>();
            var rentList = await _db.RentOrder.FromSqlRaw(" select * from rent_list where ( pay_option = '招待' "
                + " or exists ( select 'a' from order_online where rent_list.order_id = order_online.id and pay_state = 1 ) ) "
                + " and create_date >= '" + startDate.ToShortDateString() + "' and create_date < '" + endDate.AddDays(1).ToShortDateString() + "' "
                ).OrderBy(r => r.shop).OrderByDescending(r => r.create_date.Date)
                .AsNoTracking().ToListAsync();
            for (int i = 0; i < rentList.Count; i++)
            {
                RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(rentList[i].id, sessionKey, false)).Result).Value;
                if (!rentOrder.pay_option.Trim().Equals("招待")
                    && (rentOrder.order_id == 0 || rentOrder.order == null || rentOrder.order.pay_state != 1))
                {
                    continue;
                }
                if (!rentOrder.status.Equals("全部归还") && !rentOrder.status.Equals("已退款"))
                {
                    continue;
                }
                RentOrderList.ListItem item = new RentOrderList.ListItem();
                item.cell = rentOrder.cell_number.Trim();
                item.name = rentOrder.real_name.Trim();
                item.dayOfWeek = Util.GetDayOfWeek(rentOrder.create_date);
                item.staffOpenId = rentOrder.staff_open_id;
                item.staffName = rentOrder.staff_name;
                item.status = rentOrder.status;
                item.shop = rentOrder.shop.Trim();
                item.orderDate = rentOrder.create_date;
                item.payDate = (rentOrder.order != null && rentOrder.order.pay_state == 1) ?
                    rentOrder.order.pay_time : null;
                item.id = rentOrder.id;
                item.memo = rentOrder.memo;
                item.entertain = rentOrder.pay_option.IndexOf("招待") >= 0 ? "是" : "否";
                for (int j = 0; rentOrder.order_id > 0
                    && rentOrder.order != null && j < rentOrder.order.paymentList.Count; j++)
                {
                    if (rentOrder.order.payments[j].status.Trim().Equals("支付成功")
                        && rentOrder.order.payments[j].out_trade_no != null)
                    {
                        item.out_trade_no = rentOrder.order.payments[j].out_trade_no.Trim();
                        break;
                    }
                }
                for (int j = 0; rentOrder.order_id != 0 && rentOrder.order != null
                    && j < rentOrder.order.paymentList.Count; j++)
                {
                    if (rentOrder.order.payments[j].status.Trim().Equals("支付成功"))
                    {
                        RentOrderList.RentDeposit deposit = new RentOrderList.RentDeposit();
                        deposit.id = rentOrder.order.payments[j].id;
                        deposit.payDate = (DateTime)rentOrder.order.pay_time;
                        deposit.payMethod = rentOrder.order.payments[j].pay_method.Trim();
                        deposit.amount = rentOrder.order.payments[j].amount;
                        item.deposits = new RentOrderList.RentDeposit[] { deposit };
                    }
                }
                List<RentOrderList.RentRefund> refundList = new List<RentOrderList.RentRefund>();
                for (int j = 0; rentOrder.order_id != 0 && rentOrder.order != null
                    && rentOrder.order.refunds != null && j < rentOrder.order.refunds.Count; j++)
                {
                    RentOrderList.RentRefund r = new RentOrderList.RentRefund();
                    r.id = rentOrder.order.refunds[j].id;
                    r.refundDate = rentOrder.order.refunds[j].create_date;
                    r.depositId = rentOrder.order.refunds[j].payment_id;
                    r.amount = rentOrder.order.refunds[j].amount;
                    r.refund_id = rentOrder.order.refunds[j].refund_id.Trim();
                    string operOpenId = rentOrder.order.refunds[j].oper;
                    Member? refundUser = await _memberHelper.GetWholeMemberByNum(operOpenId, "wechat_mini_openid");
                    if (refundUser != null)
                    {
                        r.staffName = refundUser.real_name.Trim();
                    }
                    else
                    {
                        r.staffName = "";
                    }
                    refundList.Add(r);
                }
                item.refunds = refundList.ToArray<RentOrderList.RentRefund>();
                List<RentOrderList.Rental> rentalList = new List<RentOrderList.Rental>();
                for (int j = 0; rentOrder.order_id != 0 && rentOrder.order != null
                    && j < rentOrder.rentalDetails.Count; j++)
                {
                    if (rentOrder.rentalDetails[j] == null)
                    {
                        continue;
                    }
                    SnowmeetApi.Models.Rent.RentalDetail rentalDtl = rentOrder.rentalDetails[j];
                    bool exists = false;
                    for (int k = 0; k < rentalList.Count; k++)
                    {
                        if (rentalList[k].rentalDate.Date == rentalDtl.date.Date)
                        {
                            rentalList[k].rental += rentalDtl.rental;
                            exists = true;
                            break;
                        }
                    }
                    if (!exists)
                    {
                        RentOrderList.Rental r = new RentOrderList.Rental();
                        r.rental = rentOrder.rentalDetails[j].rental;
                        r.rentalDate = rentOrder.rentalDetails[j].date;
                        rentalList.Add(r);
                    }

                }
                item.rental = rentalList.ToArray();
                list.items.Add(item);
            }
            list.startDate = startDate;
            list.endDate = endDate;
            int dayIndex = 1;
            for (int i = list.items.Count - 1; i >= 0; i--)
            {
                list.items[i].indexOfDay = dayIndex;
                if (i > 0)
                {
                    if (list.items[i].orderDate.Date < list.items[i - 1].orderDate.Date || !list.items[i - 1].shop.Trim().Equals(list.items[i].shop.Trim()))
                    {
                        dayIndex = 1;
                    }
                    else
                    {
                        dayIndex++;
                    }
                }
                list.maxDepositsLength = Math.Max(list.maxDepositsLength,
                    (list.items[i].deposits != null) ? list.items[i].deposits.Length : 0);
                list.maxRefundLength = Math.Max(list.maxRefundLength,
                    (list.items[i].refunds != null) ? list.items[i].refunds.Length : 0);
                list.maxRentalLength = Math.Max(list.maxRentalLength,
                    (list.items[i].rental != null) ? list.items[i].rental.Length : 0);
            }
            return Ok(list);
        }
        [HttpGet("{addPayId}")]
        public async Task<ActionResult<RentAdditionalPayment>> ConfirmAdditionPayment(int addPayId, string payMethod,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            if (payMethod.Trim().Equals("微信支付"))
            {
                return BadRequest();
            }
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return NoContent();
            }
            if (!user.isStaff)
            {
                return BadRequest();
            }
            payMethod = Util.UrlDecode(payMethod);
            RentAdditionalPayment addPay = await _db.rentAdditionalPayment.FindAsync(addPayId);
            RentOrder rentOrder = await _db.RentOrder.FindAsync(addPay.rent_list_id);
            if (addPay == null || rentOrder == null)
            {
                return NotFound();
            }
            double amount = addPay.amount;
            OrderOnline order = new OrderOnline()
            {
                id = 0,
                type = "押金",
                shop = rentOrder.shop.Trim(),
                open_id = user.wlMiniOpenId.Trim(),
                name = rentOrder.real_name.Trim(),
                cell_number = rentOrder.cell_number.Trim(),
                pay_method = payMethod.Trim(),
                pay_memo = "追加押金",
                pay_state = 0,
                order_price = addPay.amount,
                order_real_pay_price = amount,
                ticket_amount = 0,
                other_discount = 0,
                final_price = amount,
                ticket_code = rentOrder.ticket_code.Trim(),
                staff_open_id = addPay.staff_open_id,
                score_rate = 0,
                generate_score = 0

            };
            await _db.OrderOnlines.AddAsync(order);
            await _db.SaveChangesAsync();
            OrderPayment payment = new OrderPayment()
            {
                id = 0,
                order_id = order.id,
                amount = addPay.amount,
                pay_method = payMethod.Trim(),
                staff_open_id = addPay.staff_open_id.Trim(),
                status = "支付成功"
            };
            //order.paymentList.Add(payment);
            await _db.OrderPayment.AddAsync(payment);
            await _db.SaveChangesAsync();
            addPay.order_id = order.id;
            addPay.is_paid = 1;
            addPay.pay_method = payMethod.Trim();
            _db.rentAdditionalPayment.Entry(addPay).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(addPay);
        }
        [HttpGet("{rentListId}")]
        public async Task<ActionResult<RentAdditionalPayment>> CreateAdditionalPayment(int rentListId, double amount, string reason,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return NoContent();
            }
            if (!user.isStaff)
            {
                return BadRequest();
            }
            RentAdditionalPayment addPay = new RentAdditionalPayment()
            {
                rent_list_id = rentListId,
                amount = amount,
                reason = Util.UrlDecode(reason),
                staff_open_id = user.member.wechatMiniOpenId.Trim(),
                pay_method = "微信支付",
                create_date = DateTime.Now
            };
            await _db.rentAdditionalPayment.AddAsync(addPay);
            await _db.SaveChangesAsync();
            return Ok(addPay);
        }
        [HttpGet("{rentAddPayId}")]
        public async Task<ActionResult<OrderOnline>> PlaceAdditionalOrder(int rentAddPayId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            List<RentAdditionalPayment> rentAddPayList = await _db.rentAdditionalPayment
                .Where(r => r.id == rentAddPayId).Include(r => r.rentOrder).AsNoTracking().ToListAsync();
            if (rentAddPayList == null || rentAddPayList.Count == 0)
            {
                return BadRequest();
            }
            RentAdditionalPayment payment = rentAddPayList[0];
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            string payMethod = payment.pay_method;
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (user == null)
            {
                return NoContent();
            }
            RentOrder rentOrder = payment.rentOrder;
            if (rentOrder == null)
            {
                return NotFound();
            }
            string shop = rentOrder.shop.Trim();
            if (shop.StartsWith("万龙"))
            {
                shop = "万龙体验中心";
            }
            OrderOnline order = new OrderOnline()
            {
                id = 0,
                type = "押金",
                shop = rentOrder.shop.Trim(),
                open_id = user.wlMiniOpenId.Trim(),
                name = rentOrder.real_name.Trim(),
                cell_number = rentOrder.cell_number.Trim(),
                pay_method = payMethod.Trim(),
                pay_memo = "追加押金",
                pay_state = 0,
                order_price = payment.amount,
                order_real_pay_price = payment.amount,
                ticket_amount = 0,
                other_discount = 0,
                final_price = payment.amount,
                ticket_code = rentOrder.ticket_code.Trim(),
                staff_open_id = payment.staff_open_id,
                score_rate = 0,
                generate_score = 0

            };
            await _db.OrderOnlines.AddAsync(order);
            await _db.SaveChangesAsync();
            payment.order_id = order.id;
            payment.order = order;
            payment.update_date = DateTime.Now;
            _db.rentAdditionalPayment.Entry(payment).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            if (order.id == 0)
            {
                return BadRequest();
            }
            OrderPaymentController _orderHelper = new OrderPaymentController(_db, _oriConfig, _httpContextAccessor);
            OrderPayment paymentReal = (OrderPayment)((OkObjectResult)(await _orderHelper.CreatePayment(order.id, payMethod, order.final_price)).Result).Value;
            paymentReal.staff_open_id = order.staff_open_id;
            order.paymentList = (new OrderPayment[] { paymentReal }).ToList();
            return Ok(order);
        }
        [HttpGet("addPayId")]
        public async Task<ActionResult<RentAdditionalPayment>> GetAddPayment(int addPayId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            List<RentAdditionalPayment> addPayList = await _db.rentAdditionalPayment.Where(r => r.id == addPayId)
                .AsNoTracking().ToListAsync();
            if (addPayList == null || addPayList.Count == 0)
            {
                return NotFound();
            }
            return Ok(addPayList[0]);
        }
        [NonAction]
        public async Task AdditionalOrderPaid(int orderId)
        {
            List<RentAdditionalPayment> addPayList = await _db.rentAdditionalPayment
                .Where(r => r.order_id == orderId).ToListAsync();
            for (int i = 0; i < addPayList.Count; i++)
            {
                RentAdditionalPayment addPay = addPayList[i];
                addPay.is_paid = 1;
                _db.rentAdditionalPayment.Entry(addPay).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<RentOrder>> SetFinish(int orderId, DateTime? finishDate,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            if (finishDate == null)
            {
                if (user.member.is_manager == 0
                && user.member.is_admin == 0
                && user.member.is_staff == 0
                )
                {
                    return BadRequest();
                }
            }
            RentOrder rentOrder = (RentOrder)((OkObjectResult)(await GetRentOrder(orderId, sessionKey)).Result).Value;
            if (rentOrder == null)
            {
                return NotFound();
            }
            if (rentOrder.finish_date == null && !rentOrder.status.Trim().Equals("已退款") && !rentOrder.status.Trim().Equals("全部归还"))
            {
                return NoContent();
            }
            RentOrderLog log = new RentOrderLog()
            {
                id = 0,
                rent_list_id = rentOrder.id,
                memo = finishDate == null ? "订单重开" : "订单完成",
                field_name = "finish_date",
                prev_value = rentOrder.finish_date == null ? null : rentOrder.finish_date.ToString(),
                oper_member_id = user.member.id
            };
            await _db.rentOrderLog.AddAsync(log);
            rentOrder.finish_date = finishDate;
            if (rentOrder.hide == 0 && finishDate != null && rentOrder.shop.Trim().Equals("万龙体验中心"))
            {
                List<RentReward> rentRewards = await _db.rentReward
                    .Where(r => r.need_correct == 1 && r.correct_rent_list_id == null)
                    .OrderBy(r => r.id).ToListAsync();
                if (rentRewards.Count > 0)
                {
                    RentReward r = rentRewards[0];
                    r.correct_rent_list_id = rentOrder.id;
                    r.update_date = DateTime.Now;
                    _db.rentReward.Entry(r).State = EntityState.Modified;
                    rentOrder.hide = 1;

                }
            }
            rentOrder.update_date = DateTime.Now;
            _db.RentOrder.Entry(rentOrder).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(rentOrder);
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<List<RentOrderLog>>> GetRentOrderLogs(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            return await _db.rentOrderLog.Where(l => l.rent_list_id == orderId)
                .Include(l => l.member).OrderByDescending(l => l.id).ToListAsync();
        }
        [HttpPost("{rentOrderId}")]
        public async Task<ActionResult<RentOrder>> Refund([FromRoute] int rentOrderId,
            [FromBody] List<OrderPaymentRefund> refundList, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentOrder rentOrder = await _db.RentOrder.FindAsync(rentOrderId);
            if (rentOrder == null || rentOrder.order_id == null || rentOrder.order_id <= 0)
            {
                return NotFound();
            }
            OrderPaymentController _refunder = new OrderPaymentController(_db, _oriConfig, _httpContextAccessor);
            for (int i = 0; i < refundList.Count; i++)
            {
                OrderPaymentRefund refund = refundList[i];
                try
                {
                    await _refunder.Refund(refund.payment_id, refund.amount, "租赁退押金", sessionKey, sessionType);
                }
                catch
                {

                }
            }
            RentOrder order = (RentOrder)((OkObjectResult)(await GetRentOrder(rentOrderId, sessionKey, false)).Result).Value;
            return Ok(order);
        }
        [HttpPost]
        public async Task<ActionResult<RentReward>> RewardRefund([FromBody] RentReward reward,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            reward.oper_member_id = user.member.id;
            await _db.rentReward.AddAsync(reward);
            await _db.SaveChangesAsync();
            OrderPaymentController _refunder = new OrderPaymentController(_db, _oriConfig, _httpContextAccessor);
            bool allSuccess = true;
            for (int i = 0; i < reward.rentRewardRefunds.Count; i++)
            {
                RentRewardRefund r = reward.rentRewardRefunds[i];
                try
                {
                    OrderPaymentRefund refund = (OrderPaymentRefund)((OkObjectResult)(await _refunder.Refund(r.payment_id, r.amount, "销售抵扣租赁", sessionKey, sessionType)).Result).Value;
                    r.refund_id = refund.id;
                    r.update_date = DateTime.Now;
                    _db.rentRewardRefund.Entry(r).State = EntityState.Modified;
                    if (refund.refund_id.Trim().Equals(""))
                    {
                        allSuccess = false;
                    }
                }
                catch
                {
                    allSuccess = false;
                }
            }
            if (allSuccess)
            {
                reward.refund_finish = 1;
                reward.update_date = DateTime.Now;
                RentOrder rentOrder = await _db.RentOrder.FindAsync(reward.rent_list_id);
                if (rentOrder.finish_date != null)
                {
                    DateTime fDate = (DateTime)rentOrder.finish_date;
                    if (fDate.Year == reward.create_date.Year
                        && fDate.Month == reward.create_date.Month)
                    {
                        reward.need_correct = 0;
                    }
                }
                else
                {
                    reward.need_correct = 0;
                }
                _db.rentReward.Entry(reward).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();

            for (int i = 0; i < reward.rentRewardRefunds.Count; i++)
            {
                RentRewardRefund rewardRefund = reward.rentRewardRefunds[i];
                await _db.rentRewardRefund.Entry(rewardRefund).Reference(r => r.payment).LoadAsync();
                await _db.rentRewardRefund.Entry(rewardRefund).Reference(r => r.refund).LoadAsync();
            }

            return Ok(reward);
        }
        [HttpGet("{addPayId}")]
        public async Task<ActionResult<RentAdditionalPayment>> GetAdditionalPayment(int addPayId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            UnicUser user = await Util.GetUser(sessionKey, _db);
            if (!user.isAdmin)
            {
                return BadRequest();
            }
            RentAdditionalPayment payment = await _db.rentAdditionalPayment.FindAsync(addPayId);
            if (payment == null)
            {
                return NotFound();
            }
            return Ok(payment);
        }
        [NonAction]
        public async Task<RentProduct> GetProduct(int productId)
        {
            RentProduct product = await _db.rentProduct
                .Include(p => p.category).ThenInclude(c => c.priceList)
                .Where(p => p.id == productId).AsNoTracking().FirstAsync();
            await new RentProductAvailability(_db).ApplyAsync(new[] { product }, DateTime.Now);
            return product;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<RentCategory>>>> GetAllCategoryList()
        {
            List<RentCategory> l = await _db.rentCategory
                .Where(c => c.valid == 1 && c.code.Length == 2)
                .AsNoTracking().OrderBy(c => c.code).ToListAsync();
            for (int i = 0; i < l.Count; i++)
            {
                RentCategory c = l[i];
                c.children = await _db.rentCategory
                    .Where(c2 => c2.valid == 1 && c2.code.StartsWith(c.code) && c2.code.Length == 4)
                    .AsNoTracking().OrderBy(c2 => c2.code).ToListAsync();
                if (c.children.Count == 0)
                {
                    c.children = null;
                }
            }
            return Ok(new ApiResult<List<RentCategory>>()
            {
                code = 0,
                message = "",
                data = l
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<RentPackage>>>> GetRentPackageList(string? shop = null, bool fallbackExperience = false)
        {
            List<RentPackage> list = await _db.rentPackage.Include(c => c.rentPackageCategoryList)
                .ThenInclude(rpc => rpc.rentCategory)
                .Where(r => r.valid == 1 && (r.shop == null || shop == null || r.shop == shop))
                .OrderByDescending(r => r.id).ToListAsync();
            if (fallbackExperience && shop?.Trim() == "万龙服务中心"
                && !list.Any(p => p.shop != null && p.shop.Trim() == "万龙服务中心"))
            {
                var fallback = await _db.rentPackage.Include(c => c.rentPackageCategoryList).ThenInclude(rpc => rpc.rentCategory)
                    .Where(r => r.valid == 1 && r.shop != null && r.shop.Trim() == "万龙体验中心")
                    .OrderByDescending(r => r.id).AsNoTracking().ToListAsync();
                list.AddRange(fallback);
            }
            return Ok(new ApiResult<List<RentPackage>>()
            {
                code = 0,
                message = "",
                data = list
            });
        }
        [HttpGet("{packageId}")]
        public async Task<ActionResult<ApiResult<RentPackage>>> GetRentPackage(int packageId)
        {
            RentPackage rp = await _db.rentPackage
                .Include(r => r.rentPackageCategoryList.Where(rc => rc.valid))
                    .ThenInclude(r => r.rentCategory)
                .Include(r => r.rentPackagePriceList)
                .Where(r => r.id == packageId).FirstAsync();
            return Ok(new ApiResult<RentPackage>()
            {
                code = 0,
                message = "",
                data = rp
            });
        }
        [HttpGet("{barCode}")]
        public async Task<ActionResult<ApiResult<RentProduct?>>> GetRentProductByBarcode(string barCode)
        {
            List<RentProduct> productList = await _db.rentProduct
                .Where(p => p.barcode.Trim().Equals(barCode.Trim()))
                .OrderByDescending(p => p.id).AsNoTracking().ToListAsync();
            if (productList == null || productList.Count <= 0)
            {
                return Ok(new ApiResult<object?>()
                {
                    code = 1,
                    message = "找不到该商品",
                    data = null
                });
            }
            else
            {
                RentProduct p = await GetProduct(productList[0].id);
                return Ok(new ApiResult<RentProduct>()
                {
                    code = 0,
                    message = "",
                    data = p
                });
            }
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<RentProduct>>>> GetRentProductFuzzy(string key, int? categoryId, bool topCategory = false)
        {
            key = Util.UrlDecode(key ?? "");
            string keyLower = key.ToLower();
            List<RentProduct> products = await _db.rentProduct
                .Where(p => p.valid == 1
                    && ((p.barcode != null && p.barcode.Contains(key))
                        || (p.name != null && p.name.ToLower().Contains(keyLower))))
                .Include(p => p.category).AsNoTracking().ToListAsync();
            if (categoryId != null)
            {
                RentCategory? category = await _db.rentCategory.Where(c => c.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
                if (category == null)
                {
                    return Ok(new ApiResult<List<RentProduct>>()
                    {
                        code = 0,
                        message = "",
                        data = new List<RentProduct>()
                    });
                }
                string catCode = (category.code ?? "").Trim();
                string prefix = topCategory ? TopRentCategoryCode(catCode) : catCode;
                HashSet<int> allowedCategoryIds = string.IsNullOrEmpty(prefix)
                    ? new HashSet<int> { categoryId.Value }
                    : (await _db.rentCategory.Where(c => c.code.StartsWith(prefix)).Select(c => c.id).ToListAsync()).ToHashSet();
                allowedCategoryIds.Add(categoryId.Value);
                products = products.Where(p => allowedCategoryIds.Contains(p.category_id)).ToList();
            }
            await new RentProductAvailability(_db).ApplyAsync(products, DateTime.Now);
            return Ok(new ApiResult<List<RentProduct>>()
            {
                code = 0,
                message = "",
                data = products
            });
        }
        [HttpGet("{categoryId}")]
        public async Task<ActionResult<ApiResult<List<RentProduct>?>>> GetRentProductByCategory(int categoryId)
        {
            RentCategory category = await _db.rentCategory.Where(c => c.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
            if (category == null)
            {
                return Ok(new ApiResult<List<RentProduct>?>()
                {
                    code = 1,
                    message = "分类不存在",
                    data = null
                });
            }
            List<RentProduct> products = await _db.rentProduct
                .Include(p => p.category)
                .Where(p => p.valid == 1 && (p.category.code.StartsWith(category.code) || p.category_id == categoryId))
                //.Include(p => p.category)
                .AsNoTracking().ToListAsync();
            await new RentProductAvailability(_db).ApplyAsync(products, DateTime.Now);
            return Ok(new ApiResult<List<RentProduct>>()
            {
                code = 0,
                message = "",
                data = products
            });
        }
        [HttpGet("{categoryId}")]
        public async Task<ActionResult<ApiResult<RentPackage?>>> DeleteRentPackage(int categoryId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey).Trim();
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentPackage package = await _db.rentPackage
                .Where(r => r.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
            RentPackage ori = await _db.rentPackage
                .Where(r => r.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
            if (package == null)
            {
                return Ok(new ApiResult<RentPackage?>()
                {
                    code = 1,
                    message = "找不到该套餐",
                    data = null
                });
            }
            package.valid = 0;
            package.update_date = DateTime.Now;
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<RentPackage>(ori, package, null, staff.id, "删除套餐");
            for (int i = 0; i < logs.Count; i++)
            {
                await _db.coreDataModLog.AddAsync(logs[i]);
            }
            _db.rentPackage.Entry(package).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<RentPackage>()
            {
                code = 0,
                message = "",
                data = package
            });
        }
        // isTest：店员在顾客信息页勾了「这是测试订单」，订单记为测试单（is_test=1）
        private static bool ValidCrossShopRentals(string shop, IEnumerable<Rental> rentals)
        {
            shop = (shop ?? "").Trim();
            foreach (var rental in rentals ?? Enumerable.Empty<Rental>())
            foreach (var item in rental.rentItems ?? new List<Models.RentItem>())
            {
                if (item.noNeed) continue;
                if (item.pick_type != "异店租赁" && string.IsNullOrWhiteSpace(item.pickup_shop)) continue;
                var allowed = shop == "崇礼旗舰店"
                    ? new[] { "万龙服务中心", "万龙体验中心" }
                    : shop == "万龙体验中心" ? new[] { "万龙服务中心" }
                    : shop == "万龙服务中心" ? new[] { "万龙体验中心" }
                    : Array.Empty<string>();
                if (item.pick_type != "异店租赁" || !allowed.Contains(item.pickup_shop)) return false;
                item.atOnce = false;
            }
            return true;
        }

        [HttpPost]
        public async Task<ActionResult<ApiResult<Models.Order?>>> SaveRentRecept([FromBody] Models.Order order,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid",
            [FromQuery] bool isTest = false, [FromQuery] int? receptCheckinId = null, [FromQuery] bool benefitOptions = false)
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
            if (!ValidCrossShopRentals(order.shop, order.rentals))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "异店领取门店不符合开单门店规则", data = null });
            if (benefitOptions && order.rentals.Any(r => (r.benefit_mode == "none" || r.benefit_mode == "auto") && r.coach_card_id != null))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "优惠选择冲突，请重新选择" });
            await using var receptTransaction = receptCheckinId != null && _db.Database.CurrentTransaction == null
                ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
            bool linkedReceptMember;
            try { linkedReceptMember = await new ReceptOrderMemberService(_db).PrepareAsync(order, staff.id, receptCheckinId); }
            catch (InvalidOperationException ex) { return Ok(new ApiResult<Models.Order?> { code = 1, message = ex.Message }); }
            order.needRender = false;
            // 学员卡校验（2026-10-30）：所选的卡必须属于该订单会员、已领取、在有效期内，否则清掉，不让无效卡留在草稿里
            for (int i = 0; i < order.rentals.Count; i++)
            {
                if (order.rentals[i].coach_card_id == null)
                {
                    continue;
                }
                CoachCard? pickedCard = order.member_id == null ? null
                    : await _db.coachCard.Where(c => c.id == order.rentals[i].coach_card_id).AsNoTracking().FirstOrDefaultAsync();
                if (order.member_id == null || !CoachCardRules.IsEffective(pickedCard, order.member_id.Value, DateTime.Now))
                {
                    order.rentals[i].coach_card_id = null;
                }
            }
            // 找回中断单时前端会原样带回 GetReceptingOrder 包含的 member / memberSocialAccounts 导航对象。
            // 下面 else 分支的 _db.Update(order) 会把整图标脏级联更新（含 member 子图），SaveChanges 抛错被
            // try/catch 静默吞掉 → 租金修改、新增套餐全都不落库。SaveRentRecept 只管 order 标量 + rentals 子图，
            // member_id / staff_id 是独立标量列，置空导航对象不影响归属。与下面 details / category 同属防级联清理。
            order.member = null;
            order.staff = null;
            // 保证金记录只由 PlaceRentOrder 生成，草稿保存不接收、也不改写它。「去结算」后小程序把订单脱钩成
            // id=0 的新单，却会带着刚生成的保证金记录：新单分支 AddAsync 会把它们按已有 id 插入
            // （SQL 544 / 同 id 重复跟踪，页面只看到 500，2026-11-12 生产实录）；更新分支 Update 则会把前端值写回。
            // 这条记录同时挂在两处：订单级 order.guarantys（Guaranty.order_id）和租赁级 rental.guaranties（biz_id），
            // 两处都要清（11-13 只清了租赁级，11-14 杨天帅又 500 一次）。
            // 用空列表而不是 null：Order / Rental 的汇总属性直接 foreach 这两个集合。
            order.guarantys = new List<Guaranty>();
            for (int i = 0; i < order.rentals.Count; i++)
            {
                order.rentals[i].details = null;
                order.rentals[i].guaranties = new List<Guaranty>();
                for (int j = 0; j < order.rentals[i].rentItems.Count; j++)
                {
                    order.rentals[i].rentItems[j].category = null;
                }
            }
            // 「已核验本人」由后端定，不采信前端带来的值：开单前扫码报到验证过本人的，订单一生成就是 1
            var (prevVerified, verified, checkinId) = await new QrCodeController(_db, _oriConfig, _httpContextAccessor)
                .ResolveReceptOrderVerified(order, staff.id);
            order.wechat_unverified = verified;
            if (order.create_date == null)
            {
                order.create_date = DateTime.Now;
                for (int i = 0; i < order.rentals.Count; i++)
                {
                    if (order.rentals[i].create_date == null)
                    {
                        order.rentals[i].create_date = DateTime.Now;
                    }
                    for (int j = 0; j < order.rentals[i].rentItems.Count; j++)
                    {
                        if (order.rentals[i].rentItems[j].create_date == null)
                        {
                            order.rentals[i].rentItems[j].create_date = DateTime.Now;
                        }
                    }
                }
            }
            if (order.id == 0)
            {
                if (order.type == "租赁" && WanlongShareRules.IsWanlongShop(order.shop)
                    && DateTime.Now >= WanlongDecemberShareService.Start)
                    order.hide = true;
                if (!isTest && _httpContextAccessor.HttpContext.Request.Host.Value != null
                && _httpContextAccessor.HttpContext.Request.Host.Value.Equals("mini.snowmeet.top"))
                {
                    order.is_test = 0;
                }
                else
                {
                    order.is_test = 1;
                }
                order.staff_id = staff.id;
                order.create_date = DateTime.Now;
                order.valid = 0;
                order.recepting = 1;
                for (int i = 0; i < order.rentals.Count; i++)
                {
                    Rental rental = order.rentals[i];
                    for (int j = 0; j < rental.rentItems.Count; j++)
                    {
                        Models.RentItem item = rental.rentItems[j];
                        item.logs = null;
                    }
                    rental.details = null;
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
                    await _db.coreDataModLog.AddAsync(
                        SnowmeetApi.Helpers.OrderVerifiedRules.ChangeLog(order.id, true, staff.id, checkinId));
                    await _db.SaveChangesAsync();
                }
            }
            else
            {
                // 草稿保存的客户端数据不能覆盖服务端设置的隐匿状态。
                var savedOrder = await _db.order.AsNoTracking().Where(o => o.id == order.id)
                    .Select(o => new { o.type, o.shop, o.create_date, o.valid, o.hide }).FirstOrDefaultAsync();
                if (savedOrder != null && savedOrder.type == "租赁" && savedOrder.create_date >= WanlongDecemberShareService.Start
                    && WanlongShareRules.IsWanlongShop(savedOrder.shop))
                    order.hide = savedOrder.valid == 0 || savedOrder.hide;
                if (verified != prevVerified)
                {
                    await _db.coreDataModLog.AddAsync(
                        SnowmeetApi.Helpers.OrderVerifiedRules.ChangeLog(order.id, verified, staff.id, checkinId));
                }
                if (isTest)
                {
                    order.is_test = 1;
                }
                for (int i = 0; i < order.rentals.Count; i++)
                {
                    int rentalId = order.rentals[i].id;
                    if (rentalId > 0)
                    {
                        List<RentalPricePreset> presets = await _db.rentalPricePreset
                            .Where(r => r.rental_id == rentalId).AsNoTracking().ToListAsync();
                        for (int j = 0; j < presets.Count; j++)
                        {
                            _db.rentalPricePreset.Remove(presets[j]);
                        }
                    }
                }
                List<Rental> newRentals = order.rentals.Where(r => r.id == 0).ToList();
                for (int i = 0; i < newRentals.Count; i++)
                {
                    Rental newRental = newRentals[i];
                    newRental.order_id = order.id;
                    newRental.create_date = DateTime.Now;
                    for (int j = 0; newRental.pricePresets != null && j < newRental.pricePresets.Count; j++)
                    {
                        RentalPricePreset preset = newRental.pricePresets[j];
                        preset.rental_id = newRental.id;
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
                }

                List<Rental> rentals = order.rentals;
                List<Models.Rental> oriRentals = await _db.rental.Include(r => r.rentItems)
                .Where(r => r.order_id == order.id).AsNoTracking().ToListAsync();
                for (int i = 0; i < oriRentals.Count; i++)
                {
                    Rental ori = oriRentals[i];
                    if (rentals.Where(r => r.id == ori.id).ToList().Count == 0)
                    {
                        for (int j = 0; j < ori.rentItems.Count; j++)
                        {
                            _db.rentItem.Remove(ori.rentItems[j]);
                        }
                        List<RentalPricePreset> presets = await _db.rentalPricePreset
                        .Where(r => r.rental_id == ori.id).AsNoTracking().ToListAsync();
                        for (int j = 0; j < presets.Count; j++)
                        {
                            _db.rentalPricePreset.Remove(presets[j]);
                        }
                        try
                        {
                            _db.rental.Remove(ori);
                        }
                        catch (Exception ex)
                        {
                            Console.WriteLine(ex.Message);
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
                }
            }
            if (benefitOptions)
            {
                foreach (var rental in order.rentals.Where(r => r.id > 0 && r.benefit_mode != null))
                {
                    if (rental.benefit_mode != "auto" && rental.benefit_mode != "none" && rental.benefit_mode != "manual")
                        return Ok(new ApiResult<Models.Order?> { code = 1, message = "优惠选择无效" });
                    if (!await _db.rental.AnyAsync(r => r.id == rental.id && r.order_id == order.id))
                        return Ok(new ApiResult<Models.Order?> { code = 1, message = "租赁项目不属于当前订单" });
                    var pref = await _db.rentalBenefitRentalPreference.FirstOrDefaultAsync(p => p.rental_id == rental.id);
                    if (rental.benefit_mode == "auto")
                    {
                        if (pref != null) _db.rentalBenefitRentalPreference.Remove(pref);
                    }
                    else
                    {
                        if (pref == null) { pref = new RentalBenefitRentalPreference { rental_id = rental.id }; _db.rentalBenefitRentalPreference.Add(pref); }
                        else _db.Entry(pref).State = EntityState.Modified;
                        pref.mode = rental.benefit_mode; pref.staff_id = staff.id; pref.update_date = DateTime.Now;
                    }
                }
                await _db.SaveChangesAsync();
            }
            for (int i = 0; i < order.rentals.Count; i++)
            {
                Rental rental = order.rentals[i];
                for (int j = 0; j < rental.rentItems.Count; j++)
                {
                    Models.RentItem item = rental.rentItems[j];
                    item.category = await _db.rentCategory.Where(c => c.id == item.category_id).AsNoTracking().FirstOrDefaultAsync();
                }
            }
            // 已废弃：原先雪板类租赁默认追加对讲机的逻辑，暂时停用
            // if (order.needIntercom != false)
            // {
            //     order = await AddInterCom(order);
            // }
            if (order.type == "租赁")
            {
                for (int i = 0; i < order.rentals.Count; i++)
                {
                    Rental rental = order.rentals[i];
                    if (rental.category_id != null)
                    {
                        rental = await BuildAssociates(rental);
                    }
                    if (order.shop == "崇礼旗舰店")
                    {
                        if (rental.package_id == 29 || rental.package_id == 30)
                        {
                            order.needRender = await SetRentItemDefaults(rental);
                        }
                    }
                }
            }
            if (receptTransaction != null) await receptTransaction.CommitAsync();
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [NonAction]
        public async Task<bool> SetRentItemDefaults(Rental rental)
        {
            bool changed = false;
            for (int j = 0; j < rental.rentItems.Count; j++)
            {
                Models.RentItem item = rental.rentItems[j];
                if (item.category == null)
                {
                    item.category = await _db.rentCategory.Where(c => c.id == item.category_id).AsNoTracking().FirstOrDefaultAsync();
                }

                bool unNeedFillInfo = false;
                switch (item.category_id)
                {
                    case 27:
                    case 40:
                    case 42:
                    case 46:
                    case 47:
                    case 48:
                    case 76:
                    case 77:
                    case 78:
                    case 79:
                    case 80:
                    case 81:
                    case 82:
                    case 85:
                        unNeedFillInfo = true;
                        break;
                    default:
                        break;
                }
                if (item.name == null && unNeedFillInfo)
                {
                    item.name = item.category.name.Trim();
                    item.noCode = true;
                    changed = true;
                }
            }
            return changed;
        }
        [NonAction]
        public async Task<Rental> BuildAssociates(Rental rental)
        {
            Models.RentItem item = rental.rentItems.Where(r => !r.is_associate).FirstOrDefault();
            List<RentCategoryAssociate> assoCateList = await _db.rentCategoryAssociate.Include(a => a.category)
                .Where(a => a.valid && a.category_id == item.category_id).AsNoTracking().ToListAsync();
            List<Models.RentItem> assoItems = rental.rentItems.Where(r => r.is_associate && r.valid == 1).ToList();
            for (int i = 0; i < assoItems.Count; i++)
            {
                if (!assoCateList.Any(a => a.associate_id == assoItems[i].category_id))
                {
                    assoItems[i].valid = 0;
                    assoItems[i].update_date = DateTime.Now;
                    _db.rentItem.Entry(assoItems[i]).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }
            for (int i = 0; i < assoCateList.Count; i++)
            {
                if (!rental.rentItems.Any(r => r.is_associate && r.category_id == assoCateList[i].associate_id))
                {
                    Models.RentItem assoItem = new Models.RentItem()
                    {
                        id = 0,
                        rental_id = rental.id,
                        category_id = assoCateList[i].associate_id,
                        class_name = assoCateList[i].category.name,
                        valid = 1,
                        is_associate = true,
                        noCode = true,
                        atOnce = true
                    };
                    await _db.rentItem.AddAsync(assoItem);
                    await _db.SaveChangesAsync();
                    assoItem.category = await _db.rentCategory.Where(c => c.id == assoItem.category_id)
                        .AsNoTracking().FirstOrDefaultAsync();
                }
            }
            return rental;
        }
        [NonAction]
        public async Task<Models.Order> AddInterCom(Models.Order order)
        {
            bool exists = true;
            if (order.shop.IndexOf("万龙") < 0 && order.shop.IndexOf("旗舰") < 0)
            {
                return order;
            }
            List<Rental> rentals = await _db.rental.Where(r => r.order_id == order.id && r.category_id == 94)
                .AsNoTracking().ToListAsync();
            if (rentals == null || rentals.Count == 0)
            {
                for (int i = 0; exists && i < order.rentals.Count; i++)
                {
                    Rental rentalExists = order.rentals[i];
                    if (rentalExists.package_id != null)
                    {
                        RentPackage package = await _db.rentPackage.Where(p => p.id == rentalExists.package_id)
                            .AsNoTracking().FirstOrDefaultAsync();
                        if (package != null
                            && (package.name.IndexOf("板") >= 0 || package.name.IndexOf("On套餐") >= 0
                            || package.name.IndexOf("FIS") >= 0))
                        {
                            exists = false;
                        }

                    }
                    else
                    {
                        for (int j = 0; exists && rentalExists.rentItems != null && j < rentalExists.rentItems.Count; j++)
                        {
                            Models.RentItem rentItemExists = rentalExists.rentItems[j];
                            if (rentItemExists.category_id == 2
                            || rentItemExists.category_id == 3
                            || rentItemExists.category_id == 4
                            || rentItemExists.category_id == 6
                            || rentItemExists.category_id == 7
                            || rentItemExists.category_id == 23
                            || rentItemExists.category_id == 24
                            || rentItemExists.category_id == 40
                            || rentItemExists.category_id == 42
                            || rentItemExists.category_id == 69)
                            {
                                exists = false;
                            }
                        }
                    }

                }

            }

            if (exists)
            {
                return order;
            }
            string name = "小米对讲机";
            int categoryId = 94;
            RentCategory category = await _db.rentCategory.Where(c => c.id == categoryId)
                .AsNoTracking().FirstOrDefaultAsync();
            Rental rental = new Rental()
            {
                order_id = order.id,
                category_id = categoryId,
                name = name,
                start_date = DateTime.Now.Date,
                valid = 1,
                memo = "租赁装备赠送",
                guaranty = 0,
                noGuaranty = true
            };
            Models.RentItem item = new Models.RentItem()
            {
                rental_id = rental.id,
                class_name = name,
                category_id = categoryId,
                valid = 1,
                noCode = true,
                atOnce = true
            };
            rental.rentItems.Add(item);
            RentalPricePreset preset = new RentalPricePreset()
            {
                rental_id = rental.id,
                rent_type = "日场",
                price = 0,
                manual = true
            };
            rental.pricePresets.Add(preset);
            await _db.rental.AddAsync(rental);
            Rental rental2 = new Rental()
            {
                order_id = order.id,
                category_id = categoryId,
                name = name,
                start_date = DateTime.Now.Date,
                valid = 1,
                memo = "租赁装备赠送",
                guaranty = 0,
                noGuaranty = true,
            };
            Models.RentItem item2 = new Models.RentItem()
            {
                rental_id = rental2.id,
                class_name = name,
                category_id = categoryId,
                valid = 1,
                noCode = true,
                atOnce = true
            };
            rental2.rentItems.Add(item2);
            RentalPricePreset preset2 = new RentalPricePreset()
            {
                rental_id = rental.id,
                rent_type = "日场",
                price = 0,
                manual = true
            };
            rental2.pricePresets.Add(preset2);
            await _db.rental.AddAsync(rental2);
            await _db.SaveChangesAsync();
            rental.rentItems[0].category = category;
            rental2.rentItems[0].category = category;
            order.needRender = true;
            return order;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Order>?>>> GetReceptingOrders(string? shop,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            shop = Util.UrlDecode(shop);
            List<Models.Order> orders = await _db.order
                .Include(o => o.staff)
                .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                .Where(o => (o.shop.Trim().Equals(shop) || shop == "" || shop == null) && o.valid == 0 && o.recepting == 1 && o.create_date.Date == DateTime.Now.Date)
                .OrderByDescending(o => o.id).AsNoTracking().ToListAsync();
            return Ok(new ApiResult<List<Models.Order>?>()
            {
                code = 0,
                message = "",
                data = orders
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> GetReceptingOrder(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid", bool benefitOptions = false)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.Order order = await _db.order
                .Include(o => o.rentals).ThenInclude(r => r.rentItems)
                .Include(o => o.rentals).ThenInclude(r => r.pricePresets)
                .Include(o => o.cares).ThenInclude(c => c.careImages).ThenInclude(ci => ci.image)
                .Include(o => o.member).ThenInclude(m => m.memberSocialAccounts)
                .Where(o => o.id == orderId).FirstOrDefaultAsync();
            // 找回中断单的购物车按「添加时间正序」（先添加在上），id 自增=创建先后。
            // 原 OrderByDescending 会让后加的排最上，与开单页期望相反。
            order.rentals = order.rentals.OrderBy(r => r.id).ToList();
            if (benefitOptions)
            {
                var ids = order.rentals.Select(r => r.id).ToList();
                var prefs = await _db.rentalBenefitRentalPreference.Where(p => ids.Contains(p.rental_id)).AsNoTracking().ToListAsync();
                foreach (var rental in order.rentals) rental.benefit_mode = prefs.FirstOrDefault(p => p.rental_id == rental.id)?.mode;
            }
            order.cares = order.cares.OrderBy(c => c.id).ToList();
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });

        }
        // 学员卡（某某教练的学员卡，2026-10-30）：租赁开单页「优惠券/卡」选的那张，落 rental.coach_card_id。
        // 租赁只有一个折扣率（各店各项目通用）：某一天的日租金优惠 = 日租金 × (1 − 卡内租赁折扣率)。
        // 价格由客户端预设、服务端原先不校验，所以学员卡优惠必须在这里（生效 / 每日续租的唯一落库口）服务端强制，
        // 客户端选卡后的预填只是提示。店员手改过价格（preset.manual）的不叠加学员卡，以店员为准。
        [NonAction]
        private async Task<(CoachCard? card, double discount)> CoachRentalDiscountAsync(Models.Rental rental, DateTime date, double amount)
        {
            if (rental == null || rental.coach_card_id == null || amount <= 0)
            {
                return (null, 0);
            }
            int? memberId = await _db.order.Where(o => o.id == rental.order_id).AsNoTracking().Select(o => o.member_id).FirstOrDefaultAsync();
            if (memberId == null)
            {
                return (null, 0);
            }
            CoachCard? card = await _db.coachCard.Where(c => c.id == rental.coach_card_id).AsNoTracking().FirstOrDefaultAsync();
            if (!CoachCardRules.IsEffectiveOnDate(card, memberId.Value, date))
            {
                return (null, 0);
            }
            // 新订单使用开单时记录的折扣；上线前订单没有报价记录，继续按领取快照计价。
            var quote = await _db.coachCardRentalQuote.AsNoTracking()
                .FirstOrDefaultAsync(q => q.rental_id == rental.id && q.card_id == card!.id);
            if (quote != null) card!.rental_rate_snapshot = quote.rental_rate;
            double coachDiscount = CoachPricingService.QuoteRentalDiscount(card!, amount);
            return coachDiscount > 0 ? (card, coachDiscount) : (null, 0);
        }
        // 按本单门店、有效的价目表给租赁取某一天某一场次的价：套餐租赁先找套餐价，找不到再找分类价；单品只找分类价。
        private async Task<RentPrice?> FindCatalogPriceAsync(Models.Rental rental, string dayType, string rentType, string scene)
        {
            int shopId = 10;
            Models.Order? order = await _db.order.Where(o => o.id == rental.order_id).AsNoTracking().FirstOrDefaultAsync();
            if (order != null)
            {
                Shop? shop = await _db.shop.Where(s => s.name == order.shop).AsNoTracking().FirstOrDefaultAsync();
                if (shop != null)
                {
                    shopId = shop.id;
                }
            }
            IQueryable<RentPrice> candidates = _db.rentPrice.Where(p => p.day_type == dayType && p.rent_type == rentType
                && p.scene == scene && p.valid == 1 && p.shop_id == shopId);
            RentPrice? price = null;
            if (rental.package_id != null)
            {
                price = await candidates.Where(p => p.package_id == rental.package_id).AsNoTracking().FirstOrDefaultAsync();
            }
            if (price == null && order?.shop?.Trim() == "万龙服务中心")
            {
                int? fallbackId = await _db.shop.Where(s => s.name.Trim() == "万龙体验中心").Select(s => (int?)s.id).FirstOrDefaultAsync();
                if (fallbackId != null)
                {
                    var fallback = _db.rentPrice.Where(p => p.day_type == dayType && p.rent_type == rentType
                        && p.scene == scene && p.valid == 1 && p.shop_id == fallbackId);
                    if (rental.package_id != null)
                        price = await fallback.Where(p => p.package_id == rental.package_id).AsNoTracking().FirstOrDefaultAsync();
                }
            }
            if (price == null && rental.category_id != null)
                price = await candidates.Where(p => p.category_id == rental.category_id).AsNoTracking().FirstOrDefaultAsync();
            if (price == null && rental.category_id != null && order?.shop?.Trim() == "万龙服务中心")
            {
                int? fallbackId = await _db.shop.Where(s => s.name.Trim() == "万龙体验中心").Select(s => (int?)s.id).FirstOrDefaultAsync();
                if (fallbackId != null)
                    price = await _db.rentPrice.Where(p => p.day_type == dayType && p.rent_type == rentType
                        && p.scene == scene && p.valid == 1 && p.shop_id == fallbackId && p.category_id == rental.category_id)
                        .AsNoTracking().FirstOrDefaultAsync();
            }
            return price;
        }
        [NonAction]
        public async Task<Models.RentalDetail?> SetRentalDetail(int rentalId, DateTime date, int? staffId)
        {
            await RentalChargeLock.WaitAsync();
            try { return await SetRentalDetailCore(rentalId, date, staffId); }
            finally { RentalChargeLock.Release(); }
        }

        private async Task<Models.RentalDetail?> SetRentalDetailCore(int rentalId, DateTime date, int? staffId)
        {
            List<Models.RentalDetail> detailList = await _db.rentalDetail
                .Where(r => r.rental_id == rentalId && r.rental_date.Date == date.Date
                    && r.valid == 1 && r.charge_type == "租金")
                .AsNoTracking().ToListAsync();
            if (detailList.Count > 0)
            {
                CoreDataModLog log = CoreDataModLog.CreateManualLog("Rental", "", rentalId, "租赁开单",
                        null, null, null, null, "该笔租赁已经开始计费");
                await _db.coreDataModLog.AddAsync(log);
                await _db.SaveChangesAsync();
                return null;
            }
            string rentType = "";
            string dayType = "";
            string scene = "";
            double discount = 0;
            double? price = null;
            Models.Rental rental = await _db.rental.Where(r => r.id == rentalId).AsNoTracking().FirstOrDefaultAsync();
            RentalPricePreset? preset = await _db.rentalPricePreset
                .Where(p => p.rental_id == rentalId && p.rent_date.Date == date.Date)
                .AsNoTracking().FirstOrDefaultAsync();
            bool manualPrice = preset?.manual == true;
            if (preset != null)
            {
                rentType = preset.rent_type.Trim();
                dayType = preset.day_type.Trim();
                scene = preset.scene.Trim();
                discount = preset.discount;
                price = preset.price;
            }
            else
            {
                Models.RentalDetail prevRentalDetail = await _db.rentalDetail
                    .Where(r => r.rental_id == rentalId && r.rental_date.Date < date.Date)
                    .OrderByDescending(r => r.rental_date).AsNoTracking().FirstOrDefaultAsync();
                if (prevRentalDetail == null)
                {
                    rentType = "日场";
                }
                else
                {
                    rentType = "多日";
                }
                if (date.DayOfWeek == DayOfWeek.Sunday || date.DayOfWeek == DayOfWeek.Saturday)
                {
                    dayType = "周末";
                }
                else
                {
                    dayType = "平日";
                }

                if (rental == null)
                {
                    CoreDataModLog log = CoreDataModLog.CreateManualLog("Rental", "", rentalId, "租赁开单",
                        null, null, null, null, "未找到租赁订单");
                    await _db.coreDataModLog.AddAsync(log);
                    await _db.SaveChangesAsync();
                    return null;
                }
                scene = "门市";
                RentalPricePreset? manualPreset = await _db.rentalPricePreset
                    .Where(p => p.rental_id == rentalId && p.manual).AsNoTracking().FirstOrDefaultAsync();
                if (manualPreset != null)
                {
                    price = manualPreset.price;
                    manualPrice = true;
                }
            }
            // 起租日没有价格预设时按价目表取价：套餐租赁取套餐价（package_id），没有再取分类价；单品取分类价。
            // 只取本店、有效的价目（和 ContinueRental 一致）。以前这里套餐和分类的条件写反了，
            // 套餐租赁在没有预设的日期（比如「延时租赁」起租日是明天）会取成分类价，甚至取不到价、不记第一天租金。
            // 旗舰店单日统一按门市日场价；保留手工定价与多日租金重算的既有规则。
            bool flagshipSingleDay = !manualPrice && rentType != "多日"
                && ContinueRentRules.UsesMultiDayFromFirstDay(await ShopNameOfRentalAsync(rental));
            if (flagshipSingleDay)
            {
                rentType = "日场";
                scene = RentSceneRules.Shop;
                price = null;
            }
            RentPrice? rentPrice = await FindCatalogPriceAsync(rental, dayType, rentType, scene);
            if (rentPrice == null && price == null)
            {
                CoreDataModLog log = CoreDataModLog.CreateManualLog("Rental", "", rentalId, "租赁开单",
                   null, null, null, null, "租赁价格未确认");
                await _db.coreDataModLog.AddAsync(log);
                await _db.SaveChangesAsync();
                return null;
            }
            if (price == null)
            {
                price = rentPrice.price;
            }
            // 学员卡：与预设减免取大（不叠加）；店员手改价（manual）的不套
            CoachCard? coachCard = null;
            double coachDiscount = 0;
            if (!manualPrice)
            {
                (coachCard, coachDiscount) = await CoachRentalDiscountAsync(rental, date, (double)price);
                if (coachCard != null && coachDiscount > discount)
                {
                    discount = coachDiscount;
                }
                else
                {
                    coachCard = null;
                }
            }
            Models.RentalDetail detail = new Models.RentalDetail()
            {
                id = 0,
                rental_id = rentalId,
                rent_price_id = rentPrice == null ? null : rentPrice.id,
                // 记下这天租金是门市价还是预约价：来自价格预设的 scene（开单时店员选的），没有预设按门市
                scene = RentSceneRules.Normalize(scene),
                charge_type = "租金",
                rental_date = date,
                rent_item_id = null,
                amount = (double)price,
                memo = flagshipSingleDay ? ContinueRentRules.FlagshipSingleDayMemo : "",
                staff_id = staffId,
                valid = 1,
                create_date = DateTime.Now
            };
            await _db.rentalDetail.AddAsync(detail);
            await _db.SaveChangesAsync();
            if (flagshipSingleDay)
            {
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "单日基准", detail.id,
                    ContinueRentRules.FlagshipSingleDayBaseline, null, staffId, null,
                    detail.amount.ToString(System.Globalization.CultureInfo.InvariantCulture), "记录开单时门市日场价"));
                await _db.SaveChangesAsync();
            }
            if (discount > 0)
            {
                Discount discountObj = new Discount()
                {
                    id = 0,
                    amount = discount,
                    order_id = rental.order_id,
                    biz_type = "租赁",
                    biz_id = rental.id,
                    sub_biz_type = "日租金",
                    sub_biz_id = detail.id,
                    staff_id = rental.staff_id,
                    member_id = null,
                    valid = 1,
                    create_date = DateTime.Now

                };
                CoreDataModLog logD = CoreDataModLog.CreateManualLog("RentDetail", "", detail.id, "租赁开单",
                    null, null, null, null, "设置减免");
                await _db.coreDataModLog.AddAsync(logD);
                await _db.discount.AddAsync(discountObj);
                await _db.SaveChangesAsync();
            }
            if (coachCard != null)
            {
                // 每个租赁日一条使用记录（biz_id = rental.id，sub_biz_id = 当天 rental_detail.id），重复生效只记一次
                await new CoachPricingService(_db).RecordUseAsync(coachCard, rental.order_id, "租赁", rental.id, detail.id,
                    CoachCardRules.ModeRate, coachCard.rental_rate_snapshot ?? 0, (double)price, coachDiscount, DateTime.Now);
            }

            return detail;
        }
        [HttpGet]
        public async Task<Rental?> EffectRental(int rentalId, int? staffId)
        {
            Rental rental = await _db.rental.Where(r => r.id == rentalId)
                .AsNoTracking().FirstOrDefaultAsync();
            rental.valid = 1;
            rental.update_date = DateTime.Now;
            if (rental.appending != null)
            {
                rental.appending = false;
                rental.append_commit_time = DateTime.Now;
                rental.update_date = DateTime.Now;
            }
            _db.rental.Entry(rental).State = EntityState.Modified;
            List<Models.RentItem> items = await _db.rentItem.Where(i => i.rental_id == rentalId)
                .AsNoTracking()
                .ToListAsync();
            for (int i = 0; i < items.Count; i++)
            {
                Models.RentItem item = items[i];
                item.valid = 1;
                item.update_date = DateTime.Now;
                _db.rentItem.Entry(item).State = EntityState.Modified;
                // 支付完成后时间段可能刚生效：保留已支付订单，但不发放被锁定的物品。
                if (item.atOnce && !item.noNeed && !item.noCode
                    && (await new RentProductAvailability(_db).IsBlockedAsync(item.rent_product_id, item.code?.Trim(), DateTime.Now, item.category_id)
                        || await new RentProductAvailability(_db).IsBlockedForOpenRentalAsync(item.rent_product_id, item.code,
                            DateTime.Now, DateTime.Now, item.category_id)))
                {
                    item.atOnce = false;
                    await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("RentItem", "", item.id, "租赁开单",
                        null, staffId, null, null, "租赁物当前不可用，未自动发放"));
                }
                if (item.atOnce)
                {
                    RentItemLog log = new RentItemLog()
                    {
                        id = 0,
                        rent_item_id = item.id,
                        status = Models.RentItem.RentItemStatus.已发放.ToString(),
                        staff_id = staffId,
                        create_date = DateTime.Now
                    };
                    CoreDataModLog logI = CoreDataModLog.CreateManualLog("RentItem", "", item.id, "租赁开单",
                        null, null, null, null, "立即发放");
                    await _db.coreDataModLog.AddAsync(logI);
                    await _db.rentItemLog.AddAsync(log);
                    // 立即发放：同步把库存租赁物标记为「租赁中」（与手动发放 SetRentItemStatus 口径一致，
                    // 否则立即租赁生效后 rentItem 已发放但 rent_product.status 仍是「正常」，库存占用统计出错）
                    if (item.rent_product_id != null)
                    {
                        RentProduct rp = await _db.rentProduct.Where(p => p.id == item.rent_product_id).FirstOrDefaultAsync();
                        if (rp != null)
                        {
                            rp.status = "租赁中";
                            rp.update_date = DateTime.Now;
                            _db.rentProduct.Entry(rp).State = EntityState.Modified;
                        }
                    }
                }
            }
            CoreDataModLog logR = CoreDataModLog.CreateManualLog("Rental", "", rentalId, "租赁开单",
                null, null, null, null, "开始设置租金");
            await _db.coreDataModLog.AddAsync(logR);
            await _db.SaveChangesAsync();
            Rental issued = await GetRental(rentalId);
            if (AllRequiredItemsIssued(issued))
            {
                DateTime start = rental.start_date != null && rental.start_date.Value > DateTime.Now
                    ? rental.start_date.Value : DateTime.Now;
                if (rental.start_date == null || rental.start_date.Value < start)
                {
                    rental.start_date = start;
                    _db.Entry(rental).Property(r => r.start_date).IsModified = true;
                    await _db.SaveChangesAsync();
                }
                await SetRentalDetail(rentalId, start.Date, staffId);
            }
            return await GetRental(rentalId);
        }

        private static bool AllRequiredItemsIssued(Rental rental)
        {
            var required = (rental.rentItems ?? new List<Models.RentItem>())
                .Where(i => i.valid == 1 && !i.noNeed && i.status != "已更换").ToList();
            return required.Count > 0 && required.All(i => i.availableLog.Any(l => l.status == "已发放"));
        }
        [NonAction]
        public async Task<Models.Order> EffectAppendingRentals(int orderId, int paymentId)
        {
            return await RentalBenefitRefundLock.Run(_db, () => RentAppendOrderLock.Run(_db, orderId, async () =>
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                var result = await EffectAppendingRentalsCore(orderId, paymentId);
                await transaction.CommitAsync();
                return result;
            }));
        }
        [NonAction]
        private async Task<Models.Order> EffectAppendingRentalsCore(int orderId, int paymentId)
        {
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderH.GetOrder(orderId);
            if (order.availablePayments.Where(a => a.id == paymentId).ToList().Count <= 0)
            {
                return null;
            }
            for (int i = 0; order.appendingRentals != null && i < order.appendingRentals.Count; i++)
            {
                Rental appendingRental = order.appendingRentals[i];
                List<Guaranty> guaranties = appendingRental.guaranties;
                for (int j = 0; guaranties != null && j < guaranties.Count; j++)
                {
                    Guaranty g = guaranties[j];
                    if (g.payStatus != "支付完成")
                    {
                        GuarantyPayment gp = new GuarantyPayment()
                        {
                            guaranty_id = g.id,
                            payment_id = paymentId
                        };
                        await _db.guarantyPayment.AddAsync(gp);
                    }
                }
            }
            await _db.SaveChangesAsync();
            for (int i = 0; order.appendingRentals != null && i < order.appendingRentals.Count; i++)
            {
                Rental appendingRental = order.appendingRentals[i];
                _db.rental.Entry(appendingRental).State = EntityState.Detached;
                await _db.SaveChangesAsync();
                appendingRental = await EffectRental(order.appendingRentals[i].id, order.appendingRentals[i].staff_id);
            }
            return order;
        }
        [HttpGet]
        public async Task<Models.Order> EffectRentOrder(int orderId, int paymentId)
        {
            try
            {
                List<Rental> appendingRentals = await _db.rental
                    .Where(r => r.order_id == orderId && r.valid == 1 && r.appending != null && r.append_commit_time == null)
                    .AsNoTracking().ToListAsync();
                if (appendingRentals != null && appendingRentals.Count > 0)
                {
                    return await EffectAppendingRentals(orderId, paymentId);
                }
            }
            catch
            {
                return null;
            }
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            // 追加补款的重复支付回调：该支付已关联到生效的追加项时，不能再次生效整张原订单。
            bool alreadyAppliedToAppend = await (from gp in _db.guarantyPayment.AsNoTracking()
                join g in _db.guaranty.AsNoTracking() on gp.guaranty_id equals g.id
                join r in _db.rental.AsNoTracking() on g.biz_id equals (int?)r.id
                where gp.payment_id == paymentId && g.order_id == orderId && g.valid == 1
                    && g.biz_type == "租赁" && r.appending == false && r.append_commit_time != null
                select gp.guaranty_id).AnyAsync();
            if (alreadyAppliedToAppend) return await _orderHelper.GetOrder(orderId);
            Models.Order order = (await _orderHelper.GetCommonOrders(orderId, null, null, null, null, null, null)).FirstOrDefault();
            OrderPayment payment = order.availablePayments.Where(p => p.id == paymentId).FirstOrDefault();
            List<Guaranty> guaranties = new List<Guaranty>();
            double guarantyAmount = 0;
            if (order == null || payment == null || payment.status != OrderPayment.PaymentStatus.支付成功.ToString())
            {
                CoreDataModLog logOrder = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁开单",
                    null, null, null, null, "未确认支付");
                await _db.coreDataModLog.AddAsync(logOrder);
                await _db.SaveChangesAsync();
                return null;
            }
            for (int i = 0; order.rentals != null && i < order.rentals.Count; i++)
            {
                CoreDataModLog rentalLog = CoreDataModLog.CreateManualLog("Rental", "", order.rentals[i].id, "租赁下单支付回调", null, null, null, null, "开始检查租赁子订单");
                await _db.coreDataModLog.AddAsync(rentalLog);
                await _db.SaveChangesAsync();
                Rental rental = await GetRental(order.rentals[i].id);
                bool existsUnpaidGuaranty = false;
                for (int j = 0; rental.guaranties != null && j < rental.guaranties.Count; j++)
                {
                    Guaranty guaranty = rental.guaranties[j];
                    if (guaranty.payStatus != "支付成功")
                    {
                        existsUnpaidGuaranty = true;
                        continue;
                    }
                }
                if (!existsUnpaidGuaranty && rental.guaranties.Count > 0)
                {
                    CoreDataModLog logG = CoreDataModLog.CreateManualLog("Rental", "", rental.id, "租赁开单",
                    null, null, null, null, "押金重复支付");
                    await _db.coreDataModLog.AddAsync(logG);
                    await _db.SaveChangesAsync();
                    return null;
                }
                for (int j = 0; rental.guaranties != null && j < rental.guaranties.Count; j++)
                {
                    Guaranty guaranty = rental.guaranties[j];
                    if (guaranty.guarantyPayments == null || guaranty.guarantyPayments.Count == 0)
                    {
                        guaranties.Add(guaranty);
                        guarantyAmount += (double)guaranty.amount;
                    }
                }
            }
            if (Math.Round(guarantyAmount, 2) > Math.Round(payment.amount, 2))
            {
                CoreDataModLog logGP = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁开单",
                    null, null, null, null, "未足额支付押金");
                await _db.coreDataModLog.AddAsync(logGP);
                await _db.SaveChangesAsync();
                return null;
            }
            for (int i = 0; i < guaranties.Count; i++)
            {
                //Guaranty guaranty = guaranties[i];
                GuarantyPayment gp = new GuarantyPayment()
                {
                    guaranty_id = guaranties[i].id,
                    payment_id = paymentId,
                    create_date = DateTime.Now
                };

                await _db.guarantyPayment.AddAsync(gp);
            }
            CoreDataModLog log = CoreDataModLog.CreateManualLog("Order", "", order.id, "租赁开单",
                null, null, null, null, "确认押金支付");
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            for (int i = 0; i < order.rentals.Count; i++)
            {
                CoreDataModLog logR = CoreDataModLog.CreateManualLog("Rental", "", order.rentals[i].id, "租赁开单",
                null, null, null, null, "开始生效租赁子订单");
                await _db.coreDataModLog.AddAsync(logR);
                await _db.SaveChangesAsync();
                order.rentals[i] = await EffectRental(order.rentals[i].id, payment.staff_id);
            }
            return order;
        }
        [NonAction]
        public async Task<Models.Rental> GetRental(int rentalId)
        {
            Models.Rental rental = await _db.rental.Where(r => r.id == rentalId)
                .Include(r => r.staff)
                .Include(r => r.rentItems).ThenInclude(i => i.logs).ThenInclude(l => l.staff)
                .Include(r => r.rentItems).ThenInclude(i => i.category)
                .Include(r => r.details).ThenInclude(d => d.rentPrice)
                .Include(r => r.details).ThenInclude(d => d.discounts)
                .Include(r => r.discounts)
                .Include(r => r.pricePresets)
                .Include(r => r.order)
                .Include(r => r.guaranties).ThenInclude(g => g.guarantyPayments).ThenInclude(p => p.payment)
                .AsNoTracking().FirstOrDefaultAsync();
            // 当前的租赁物按开单时的顺序（id 升序，雪板在前、雪杖在后）排在前面；被更换掉的（next_id 有值）排到后面。
            // 以前同一组里按 id 倒序，订单详情页的租赁物顺序就和开单时倒过来了（2026-11-19 用户截图）。
            rental.rentItems = rental.rentItems.OrderBy(i => i.next_id).ThenBy(i => i.id).ToList();
            for (int i = 0; i < rental.rentItems.Count; i++)
            {
                Models.RentItem rentItem = rental.rentItems[i];
                // 连 discounts 一起加载：赔偿减免挂在赔偿金明细上（RentItem.totalRepairationDiscountAmount 要用）
                rentItem.repairationCharges = await _db.rentalDetail
                    .Where(r => r.rent_item_id == rentItem.id).Include(r => r.discounts).AsNoTracking().ToListAsync();
                //await _db.rentItem.Entry(rentItem).Collection(i => i.repairationCharges).LoadAsync();
            }
            return rental;
        }

        public sealed class RentalStartDateHistoryItem
        {
            public int rentalId { get; set; }
            public string? previous { get; set; }
            public string? current { get; set; }
            public string? staffName { get; set; }
            public DateTime changedAt { get; set; }
        }

        [HttpGet]
        public async Task<ActionResult<ApiResult<List<RentalStartDateHistoryItem>?>>> GetRentalStartDateHistory(
            int orderId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<List<RentalStartDateHistoryItem>?> { code = 1, message = "没有权限" });
            if (!await _db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.type == "租赁"))
                return Ok(new ApiResult<List<RentalStartDateHistoryItem>?> { code = 1, message = "未找到租赁订单" });
            var ids = await _db.rental.AsNoTracking().Where(r => r.order_id == orderId).Select(r => r.id).ToListAsync();
            var logs = await _db.coreDataModLog.AsNoTracking().Include(l => l.staff)
                .Where(l => ids.Contains(l.key_value) && (l.table_name == "rental" || l.table_name == "Rental")
                    && l.field_name == "start_date" && l.prev_value != l.current_value)
                .OrderByDescending(l => l.create_date).ThenByDescending(l => l.id).ToListAsync();
            return Ok(new ApiResult<List<RentalStartDateHistoryItem>?> { code = 0, data = logs.Select(l => new RentalStartDateHistoryItem
            {
                rentalId = l.key_value, previous = l.prev_value, current = l.current_value,
                staffName = l.staff?.name, changedAt = l.create_date
            }).ToList() });
        }

        public sealed class ChangeRentalStartDateRequest
        {
            public DateTime? expectedStart { get; set; }
            public DateTime start { get; set; }
        }

        [HttpPost("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> ChangeRentalStartDateByStaff(
            int rentalId, [FromBody] ChangeRentalStartDateRequest request, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<Models.Rental?>> Fail(string message) =>
                Ok(new ApiResult<Models.Rental?> { code = 1, message = message });
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100) return Fail("没有权限");
            if (request == null || request.start == default || request.start.Date < DateTime.Today)
                return Fail("起租日期只能选择今天或以后");
            return await RentalBenefitRefundLock.Run(_db, async () =>
            {
                await RentalChargeLock.WaitAsync();
                try
                {
                    await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                    var rental = await _db.rental.AsTracking().FirstOrDefaultAsync(r => r.id == rentalId);
                    if (rental?.order_id == null) return Fail("未找到租赁商品");
                    var order = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == rental.order_id);
                    if (ContinueRentRules.UsesMultiDayFromFirstDay(order?.shop))
                        await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:rental-charge:" + rentalId);
                    if (order == null || order.type != "租赁" || order.valid != 1 || order.closed != 0
                        || order.create_date.Date != DateTime.Today || rental.valid != 1 || rental.settled != 0)
                        return Fail("仅当天创建且仍在租的订单可以修改起租时间");
                    var current = await GetRental(rentalId);
                    if (!current.rentItems.Any(i => i.valid == 1 && !i.noNeed &&
                        (i.status == "已发放" || i.status == "暂存" || i.status == "已暂存")))
                        return Fail("商品尚未发放或已归还，无法修改起租时间");
                    if (rental.start_date != request.expectedStart) return Fail("起租时间已变化，请刷新后重试");
                    if (rental.start_date == request.start) return Ok(new ApiResult<Models.Rental?> { code = 0, data = current });
                    if (await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == order.id)
                        || await _db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == order.id)
                        || await _db.punchCardUsed.AsNoTracking().AnyAsync(p => p.order_id == order.id && p.biz_type == "租赁" && p.biz_id == rentalId && p.valid)
                        || await _db.rentalSeasonCardUse.AsNoTracking().AnyAsync(s => s.order_id == order.id && s.valid))
                        return Fail("订单已有退款或核销记录，无法自动重算，请先处理");
                    var rows = await _db.rentalDetail.AsTracking().Where(d => d.rental_id == rentalId && d.charge_type == "租金").ToListAsync();
                    var automaticFutureDates = rows.Where(d => d.valid == 1 && d.rental_date.Date > DateTime.Today
                        && d.memo == ContinueRentRules.SystemContinueMemo).Select(d => d.rental_date.Date).ToHashSet();
                    bool preserveSingleDayBaseline = ContinueRentRules.UsesMultiDayFromFirstDay(order.shop)
                        && request.start.Date == DateTime.Today
                        && rows.Count(d => d.valid == 1 && d.rental_date.Date <= DateTime.Today) == 1
                        && rows.Any(d => d.valid == 1 && d.rental_date.Date == DateTime.Today)
                        && automaticFutureDates.Count > 0
                        && rows.Where(d => d.valid == 1 && d.rental_date.Date > DateTime.Today).All(d => automaticFutureDates.Contains(d.rental_date.Date));
                    var rowIds = rows.Select(d => d.id).ToList();
                    var discounts = await _db.discount.AsTracking().Where(d => d.biz_type == "租赁" && d.biz_id == rentalId
                        && d.valid == 1 && (d.sub_biz_type == "日租金" || d.sub_biz_id == null
                            || (d.sub_biz_id != null && rowIds.Contains(d.sub_biz_id.Value)))).ToListAsync();
                    if (discounts.Any(d => d.ticket_code != null || d.sub_biz_id == null || !rowIds.Contains(d.sub_biz_id.Value)))
                        return Fail("订单包含无法自动重算的租金优惠，请先处理");
                    var presets = await _db.rentalPricePreset.AsTracking().Where(p => p.rental_id == rentalId).ToListAsync();
                    string priceScene = RentSceneRules.Normalize(presets.OrderBy(p => p.rent_date).FirstOrDefault()?.scene
                        ?? rows.OrderBy(d => d.rental_date).FirstOrDefault()?.scene);
                    // 旗舰店开单选了「连租价」：改起租时间后只剩一天也仍按多日价，当天归还时再恢复单日价。
                    var firstPreset = presets.OrderBy(p => p.rent_date).FirstOrDefault();
                    bool multiDayChosen = ContinueRentRules.UsesMultiDayFromFirstDay(order.shop)
                        && firstPreset?.manual == false && ContinueRentRules.IsMultiDayPreset(firstPreset);
                    DateTime lastDay = rows.Where(d => d.valid == 1).Select(d => (DateTime?)d.rental_date.Date).Max()
                        ?? request.start.Date;
                    if (lastDay < request.start.Date) lastDay = request.start.Date;
                    if ((lastDay - request.start.Date).TotalDays > 31) return Fail("租金明细跨度过大，请先核对");
                    var waivedIds = await _db.coreDataModLog.AsNoTracking()
                        .Where(l => l.table_name == "rental_detail" && l.field_name == "valid" && l.current_value == "0"
                            && l.manual_memo == "免除当日租金" && rowIds.Contains(l.key_value))
                        .Select(l => l.key_value).ToListAsync();
                    var waivedDates = rows.GroupBy(d => d.rental_date.Date)
                        .Where(g => !g.Any(d => d.valid == 1) && g.Any(d => waivedIds.Contains(d.id)))
                        .Select(g => g.Key).ToHashSet();
                    int chargeDays = Enumerable.Range(0, (lastDay - request.start.Date).Days + 1)
                        .Select(i => request.start.Date.AddDays(i)).Count(d => !waivedDates.Contains(d));
                    var newPrices = new List<(DateTime date, string dayType, string rentType, string scene, double amount)>();
                    var priceDates = Enumerable.Range(0, (lastDay - request.start.Date).Days + 1)
                        .Select(i => request.start.Date.AddDays(i))
                        .Concat(presets.Where(p => p.rent_date.Date > lastDay).Select(p => p.rent_date.Date))
                        .Distinct().OrderBy(d => d).ToList();
                    foreach (var date in priceDates)
                    {
                        if (date <= lastDay && waivedDates.Contains(date)) continue;
                        if (presets.Count(p => p.rent_date.Date == date) > 1) return Fail("存在重复价目，请先处理");
                        string dayType = presets.FirstOrDefault(p => p.rent_date.Date == date)?.day_type == "节假日"
                            ? "节假日" : date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
                        bool flagshipSingleDay = ContinueRentRules.UsesMultiDayFromFirstDay(order.shop) && chargeDays == 1 && date <= lastDay && !multiDayChosen;
                        string rentType = date != request.start.Date || multiDayChosen || (chargeDays >= 2 && ContinueRentRules.UsesMultiDayFromFirstDay(order.shop))
                            ? "多日" : request.start.Date != DateTime.Today ? "日场"
                            : request.start.Hour >= 16 ? "夜场" : request.start.Hour >= 13 ? "下午场" : "日场";
                        if (flagshipSingleDay) rentType = "日场";
                        string actualScene = flagshipSingleDay ? RentSceneRules.Shop : priceScene;
                        var price = await FindCatalogPriceAsync(rental, dayType, rentType, actualScene);
                        if (price?.price == null && actualScene != RentSceneRules.Shop)
                        {
                            actualScene = RentSceneRules.Shop;
                            price = await FindCatalogPriceAsync(rental, dayType, rentType, actualScene);
                        }
                        if (price?.price == null) return Fail($"{date:yyyy-MM-dd}缺少{dayType}{rentType}租金价目，无法重算");
                        if (chargeDays >= 2)
                        {
                            var reserve = await FindCatalogPriceAsync(rental, dayType, rentType, RentSceneRules.Reserve);
                            if (reserve?.price != null && reserve.price.Value < price.price.Value)
                            { price = reserve; actualScene = RentSceneRules.Reserve; }
                        }
                        newPrices.Add((date, dayType, rentType, actualScene, price.price.Value));
                    }
                    RentPrice? singleDayBaseline = null;
                    if (preserveSingleDayBaseline)
                    {
                        var dayType = newPrices.First(p => p.date == request.start.Date).dayType;
                        singleDayBaseline = await FindCatalogPriceAsync(rental, dayType, "日场", RentSceneRules.Shop);
                        if (singleDayBaseline?.price == null) return Fail("缺少门市日场价，无法重算");
                    }
                    var now = DateTime.Now;
                    foreach (var row in rows.Where(d => d.valid == 1))
                    {
                        row.valid = 0; row.update_date = now;
                        _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "valid", row.id,
                            "修改起租时间", null, staff.id, "1", "0", "起租时间变更，重新计算租金"));
                    }
                    foreach (var discount in discounts)
                    {
                        discount.valid = 0; discount.update_date = now;
                        _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("discount", "valid", discount.id,
                            "修改起租时间", null, staff.id, "1", "0", "起租时间变更，重新计算减免"));
                    }
                    var uses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rentalId
                        && rowIds.Contains(u.sub_biz_id) && u.status == CoachCardUse.StatusEffective).ToListAsync();
                    foreach (var use in uses)
                    { use.status = CoachCardUse.StatusReversed; use.reverse_date = now; use.reverse_reason = "起租时间变更"; }
                    foreach (var priorPreset in presets) { priorPreset.manual = false; priorPreset.discount = 0; }
                    foreach (var newPrice in newPrices)
                    {
                        var preset = presets.FirstOrDefault(p => p.rent_date.Date == newPrice.date);
                        if (preset == null) { preset = new RentalPricePreset { rental_id = rentalId }; _db.rentalPricePreset.Add(preset); }
                        preset.rent_date = newPrice.date; preset.rent_type = newPrice.rentType; preset.day_type = newPrice.dayType;
                        // 首日实收门市价，但保留原先的价目选择供之后发生续租时使用。
                        preset.scene = ContinueRentRules.UsesMultiDayFromFirstDay(order.shop) && chargeDays == 1 && newPrice.date <= lastDay
                            ? priceScene : newPrice.scene;
                        preset.price = newPrice.amount; preset.discount = 0; preset.manual = false; preset.update_date = now;
                    }
                    string? previous = rental.start_date?.ToString("yyyy-MM-dd HH:mm:ss");
                    rental.start_date = request.start; rental.update_date = now;
                    _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental", "start_date", rentalId,
                        "修改起租时间", null, staff.id, previous, request.start.ToString("yyyy-MM-dd HH:mm:ss"), "修改起租时间并重算租金"));
                    await _db.SaveChangesAsync();
                    foreach (var newPrice in newPrices)
                    {
                        if (newPrice.date > lastDay || waivedDates.Contains(newPrice.date)) continue;
                        var created = await SetRentalDetailCore(rentalId, newPrice.date, staff.id);
                        if (created == null) throw new InvalidOperationException("无法生成新的租金明细");
                        if (preserveSingleDayBaseline && newPrice.date == request.start.Date)
                        {
                            created.memo = ContinueRentRules.FlagshipSingleDayMemo;
                            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "单日基准", created.id,
                                ContinueRentRules.FlagshipSingleDayBaseline, null, staff.id, null,
                                singleDayBaseline!.price.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), "修改起租时间后记录单日门市价"));
                        }
                        else if (preserveSingleDayBaseline && automaticFutureDates.Contains(newPrice.date))
                            created.memo = ContinueRentRules.SystemContinueMemo;
                    }
                    await _db.SaveChangesAsync();
                    await transaction.CommitAsync();
                    return Ok(new ApiResult<Models.Rental?> { code = 0, data = await GetRental(rentalId) });
                }
                finally { RentalChargeLock.Release(); }
            });
        }


        [HttpGet("{rentItemId}")]
        public async Task<ActionResult<ApiResult<List<Models.RentItem>?>>> GetRentItemChanges(int rentItemId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.RentItem>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.RentItem item = await _db.rentItem.Where(r => r.id == rentItemId)
                .AsNoTracking().FirstOrDefaultAsync();
            if (item == null)
            {
                return Ok(new ApiResult<List<Models.RentItem>?>()
                {
                    code = 1,
                    message = "无此租赁物",
                    data = null
                });
            }
            List<Models.RentItem> logList = await GetRentItemChangesLog(item);
            return Ok(new ApiResult<List<Models.RentItem>?>()
            {
                code = 0,
                message = "",
                data = logList
            });
        }


        [NonAction]
        public async Task<List<Models.RentItem>?> GetRentItemChangesLog(Models.RentItem item)
        {
            if (item.prev_id == null)
            {
                return null;
            }
            if (item.changesLog == null)
            {
                item.changesLog = new List<Models.RentItem>();
            }
            Models.RentItem prevItem = await _db.rentItem.Where(r => r.id == item.prev_id)
                .Include(i => i.logs).AsNoTracking().FirstOrDefaultAsync();

            if (prevItem.prev_id == null)
            {
                return new List<Models.RentItem>() { prevItem };

            }
            else
            {
                item.changesLog.Add(prevItem);
                List<Models.RentItem> logList = await GetRentItemChangesLog(prevItem);
                for (int i = 0; logList != null && i < logList.Count; i++)
                {
                    item.changesLog.Add(logList[i]);
                }
                return item.changesLog; ;
            }

        }
        [HttpGet("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> GetRentalByStaff(int rentalId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "",
                    data = null
                });
            }
            Rental rental = await GetRental(rentalId);
            return Ok(new ApiResult<Models.Rental?>()
            {
                code = 0,
                message = "",
                data = rental
            });
        }
        public class AssignCrossShopItemRequest
        {
            public int? productId { get; set; }
            public string? name { get; set; }
        }

        private static string TopRentCategoryCode(string? code)
        {
            string trimmed = (code ?? "").Trim();
            return trimmed.Length >= 2 ? trimmed.Substring(0, 2) : trimmed;
        }

        private async Task<bool> IsCompatibleRentCategory(int? selectedCategoryId, int productCategoryId)
        {
            if (selectedCategoryId == productCategoryId) return true;
            if (selectedCategoryId == null) return false;
            var categories = await _db.rentCategory.AsNoTracking()
                .Where(c => c.id == selectedCategoryId || c.id == productCategoryId).ToListAsync();
            var selectedTop = TopRentCategoryCode(categories.FirstOrDefault(c => c.id == selectedCategoryId)?.code);
            var productTop = TopRentCategoryCode(categories.FirstOrDefault(c => c.id == productCategoryId)?.code);
            return !string.IsNullOrEmpty(selectedTop) && string.Equals(selectedTop, productTop, StringComparison.Ordinal);
        }

        /// <summary>异店租赁的租赁物：有领取门店，或租赁模式是「异店租赁」。</summary>
        [NonAction]
        public static bool IsCrossShopRentItem(Models.RentItem item)
            => !string.IsNullOrWhiteSpace(item.pickup_shop) || (item.pick_type ?? "").Trim() == "异店租赁";

        [HttpPost("{rentItemId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> AssignCrossShopItem(int rentItemId,
            [FromBody] AssignCrossShopItemRequest request, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            if (request?.productId == null || !await _db.trialBoard.AsNoTracking().AnyAsync(b => b.valid == 1 && b.rent_product_id == request.productId))
                return await AssignCrossShopItemCore(rentItemId, request, sessionKey, sessionType);
            return await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Run(_db,
                () => AssignCrossShopItemCore(rentItemId, request, sessionKey, sessionType));
        }

        private async Task<ActionResult<ApiResult<Models.Rental?>>> AssignCrossShopItemCore(int rentItemId,
            AssignCrossShopItemRequest request, string sessionKey, string sessionType)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "没有权限" });
            var item = await _db.rentItem.Include(i => i.logs).AsNoTracking().FirstOrDefaultAsync(i => i.id == rentItemId);
            if (request == null || item == null || item.valid != 1 || item.noNeed || string.IsNullOrWhiteSpace(item.pickup_shop) || item.status != "未发放")
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "只能录入未发放的异店租赁物" });
            string? previousValue = item.noCode ? item.name : item.code;
            // 异店租赁物（无论原本是否无码）都允许按编码选择具体租赁物，也允许录入无码装备名称；
            // 传了 productId 走带码流程（noCode=false），未传 productId 且填了 name 则走无码流程（noCode=true）。
            bool byProduct = request.productId != null && request.productId > 0;
            bool byName = !byProduct && !string.IsNullOrWhiteSpace(request.name);
            if (byName)
            {
                item.noCode = true;
                item.name = request.name!.Trim();
                item.rent_product_id = null;
                item.code = null;
            }
            else if (!byProduct)
            {
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = item.noCode ? "请输入租赁物名称" : "请选择租赁物或输入名称" });
            }
            else
            {
                var product = await _db.rentProduct.AsNoTracking().FirstOrDefaultAsync(p => p.id == request.productId && p.valid == 1);
                if (product == null || string.IsNullOrWhiteSpace(product.barcode)
                    || (!string.IsNullOrWhiteSpace(product.status) && product.status.Trim() != "正常"))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物不存在、分类不符或不可用" });
                if (await new RentProductAvailability(_db).IsBlockedAsync(product.id, null, DateTime.Now))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物当前不可用，请重新录入" });
                var rentalStart = await _db.rental.AsNoTracking().Where(r => r.id == item.rental_id)
                    .Select(r => r.start_date).FirstOrDefaultAsync();
                if (await new RentProductAvailability(_db).IsBlockedForOpenRentalAsync(product.id, null, rentalStart ?? DateTime.Now, DateTime.Now))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "该租赁物暂不可用" });
                if (!await IsCompatibleRentCategory(item.category_id, product.category_id))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物不存在、分类不符或不可用" });
                if (item.category_id != product.category_id)
                {
                    item.category_id = product.category_id;
                    item.class_name = (await _db.rentCategory.AsNoTracking().FirstOrDefaultAsync(c => c.id == product.category_id))?.name ?? item.class_name;
                }
                item.rent_product_id = product.id;
                item.code = product.barcode;
                item.name = product.name;
                item.noCode = false;   // 无码的改成带码（本来就带码的不变）
            }
            item.update_date = DateTime.Now;
            item.logs = null;
            _db.rentItem.Update(item);
            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rent_item", item.noCode ? "name" : "code", item.id,
                "录入异店租赁物", null, staff.id, previousValue, item.noCode ? item.name : item.code, item.pickup_shop));
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<Models.Rental?> { code = 0, data = await GetRental(item.rental_id.Value) });
        }

        // 设置某件租赁物的赔偿金额，可同时设置赔偿减免（discount）：
        //   · 赔偿金 = 一条 charge_type=「赔偿金」的 rental_detail（挂 rent_item_id），每次设置作废旧的、新建一条；
        //   · 赔偿减免 = 一条 discount（biz_type=租赁、biz_id=rental.id、sub_biz_type=赔偿金、sub_biz_id=这条赔偿明细的 id）。
        //     它已含在 Rental.totalDiscountAmount 里，应退押金等金额自动扣减；因为挂在赔偿明细上，万龙租赁分账不会把它当租金减免。
        //   · discount 不传（旧版小程序）= 沿用原来的减免金额（不超过新赔偿金额）；传 0 = 清掉减免；不能为负、不能大于赔偿金额。
        //   · 赔偿金额设为 0 = 取消赔偿，它的减免一并作废。
        [HttpGet("{rentItemId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> SetRentItemRepairAmount(int rentItemId,
            double amount, string sessionKey, string sessionType = "wechat_mini_openid", double? discount = null)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Models.RentItem? rentItem = await _db.rentItem.Where(r => r.id == rentItemId)
                .AsNoTracking().FirstOrDefaultAsync();
            if (rentItem == null)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "无此租赁物",
                    data = null
                });
            }
            double newAmount = amount > 0 ? amount : 0;
            if (discount != null && discount < 0)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "赔偿减免不能为负", data = null });
            }
            if (discount != null && Math.Round(discount.Value - newAmount, 2) > 0)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "赔偿减免不能大于赔偿金额", data = null });
            }
            List<Models.RentalDetail> details = await _db.rentalDetail
                .Where(d => d.rent_item_id == rentItemId && d.charge_type == "赔偿金"
                    && d.valid == 1 && d.rental_id == rentItem.rental_id)
                .AsNoTracking().ToListAsync();
            List<int> oldDetailIds = details.Select(d => d.id).ToList();
            // 原来挂在这些赔偿明细上的减免：每次设置都作废旧的，按新数字重建（不传 discount 时沿用旧金额）
            List<Discount> oldDiscounts = oldDetailIds.Count == 0 ? new List<Discount>()
                : await _db.discount.Where(d => d.valid == 1 && d.biz_type == "租赁" && d.biz_id == rentItem.rental_id
                    && d.sub_biz_id != null && oldDetailIds.Contains(d.sub_biz_id.Value)).AsNoTracking().ToListAsync();
            double oldAmount = details.Sum(d => d.amount);
            double oldDiscount = oldDiscounts.Sum(d => d.amount);
            double newDiscount = newAmount > 0 ? (discount ?? Math.Min(oldDiscount, newAmount)) : 0;
            for (int i = 0; i < details.Count; i++)
            {
                details[i].valid = 0;
                details[i].update_date = DateTime.Now;
                _db.rentalDetail.Entry(details[i]).State = EntityState.Modified;
            }
            for (int i = 0; i < oldDiscounts.Count; i++)
            {
                oldDiscounts[i].valid = 0;
                oldDiscounts[i].update_date = DateTime.Now;
                _db.discount.Entry(oldDiscounts[i]).State = EntityState.Modified;
            }
            if (newAmount > 0)
            {
                Models.Rental? parentRental = await _db.rental.Where(r => r.id == rentItem.rental_id)
                    .AsNoTracking().FirstOrDefaultAsync();
                Models.RentalDetail detail = new Models.RentalDetail()
                {
                    id = 0,
                    rental_id = (int)rentItem.rental_id,
                    rent_item_id = rentItemId,
                    charge_type = "赔偿金",
                    rental_date = DateTime.Now,
                    amount = newAmount,
                    memo = "手动设置赔偿金",
                    staff_id = staff.id,
                    valid = 1,
                    create_date = DateTime.Now
                };
                if (newDiscount > 0)
                {
                    // sub_biz_id 随赔偿明细入库时由 EF 回填（同 UpdateRentalDetails 的做法）
                    detail.discounts = new List<Discount>()
                    {
                        new Discount()
                        {
                            order_id = parentRental?.order_id,
                            amount = newDiscount,
                            biz_type = "租赁",
                            biz_id = rentItem.rental_id,
                            sub_biz_type = "赔偿金",
                            staff_id = staff.id,
                            valid = 1,
                            memo = "赔偿减免",
                            create_date = DateTime.Now
                        }
                    };
                }
                await _db.rentalDetail.AddAsync(detail);
            }
            // 留痕：赔偿金额、赔偿减免有变化才记
            const string repairScene = "租赁订单详细页设置赔偿";
            if (Math.Round(oldAmount - newAmount, 2) != 0)
            {
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental", "赔偿金额", (int)rentItem.rental_id,
                    repairScene, null, staff.id, oldAmount.ToString("0.##"), newAmount.ToString("0.##"), "租赁物 " + rentItemId));
            }
            if (Math.Round(oldDiscount - newDiscount, 2) != 0)
            {
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental", "赔偿减免", (int)rentItem.rental_id,
                    repairScene, null, staff.id, oldDiscount.ToString("0.##"), newDiscount.ToString("0.##"), "租赁物 " + rentItemId));
            }
            await _db.SaveChangesAsync();
            Rental rental = await GetRental((int)rentItem.rental_id);
            return Ok(new ApiResult<Models.Rental>()
            {
                code = 0,
                message = "",
                data = rental
            });
        }
        [HttpGet("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> ReturnAllRentItems(int rentalId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Rental rental = await GetRental(rentalId);
            ActionResult<ApiResult<Models.Rental?>> newRental = null;
            for (int i = 0; i < rental.rentItems.Count; i++)
            {
                Models.RentItem rentItem = rental.rentItems[i];
                if (rentItem.status == "已发放" && rentItem.noNeed != true)
                {
                    newRental = (ActionResult<ApiResult<Models.Rental?>>)(await SetRentItemStatus(rentItem.id, "已归还", sessionKey, sessionType));
                    if (newRental.Result is OkObjectResult ok && ok.Value is ApiResult<Models.Rental?> api && api.code != 0)
                        return newRental;
                }
            }
            return newRental;
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> RetualAllRentItemInOrderByCategory(int orderId, 
            int categoryId, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderHelper.GetOrder(orderId);
            for(int i = 0; order.rentals != null && i < order.rentals.Count; i++)
            {
                for(int j = 0; order.rentals[i].rentItems != null && j < order.rentals[i].rentItems.Count; j++)
                {
                    Models.RentItem item = order.rentals[i].rentItems[j];
                    if (item.status == "已发放" && item.noNeed != true)
                    {
                         RentCategory fatherCategory = await _db.rentCategory
                            .Where(c => c.id == categoryId && c.valid == 1)
                            .AsNoTracking().FirstOrDefaultAsync();
                        if (await _db.rentCategory.AnyAsync(c => c.id == item.category_id && c.valid == 1 && c.code.IndexOf(fatherCategory.code) == 0 ))
                        {
                            var result = await SetRentItemStatus(item.id, "已归还", sessionKey, sessionType);
                            if (result.Result is OkObjectResult ok && ok.Value is ApiResult<Models.Rental?> api && api.code != 0)
                                return Ok(new ApiResult<Models.Order?> { code = api.code, message = api.message });
                        }
                    }
                    
                }
            }
            order = await _orderHelper.GetOrder(orderId);
            for(int i = 0; order.rentals != null && i < order.rentals.Count; i++)
            {
                order.rentals[i] = await GetRental(order.rentals[i].id);
            }
            return Ok(new ApiResult<Models.Order?>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpGet("{rentItemId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> SetRentItemStatus(int rentItemId,
            string status, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            bool trialBoard = await _db.rentItem.AsNoTracking().Where(item => item.id == rentItemId).AnyAsync(item =>
                _db.trialBoard.Any(board => board.valid == 1 && (board.rent_product_id == item.rent_product_id ||
                    (item.rent_product_id == null && !item.noCode && _db.rentProduct.Any(product => product.id == board.rent_product_id
                        && product.category_id == item.category_id && product.barcode != null
                        && item.code != null && product.barcode.Trim() == item.code.Trim())))));
            int? flagshipRentalId = status != "已归还" ? null : await (from item in _db.rentItem.AsNoTracking()
                join rental in _db.rental.AsNoTracking() on item.rental_id equals rental.id
                join order in _db.order.AsNoTracking() on rental.order_id equals order.id
                where item.id == rentItemId && order.shop.Trim() == "崇礼旗舰店"
                select (int?)rental.id).FirstOrDefaultAsync();
            if (flagshipRentalId != null)
            {
                // 与夜间续租串行；归还、撤销提前续租及重算必须一起提交。
                return await RentalBenefitRefundLock.Run(_db, async () =>
                {
                    await RentalChargeLock.WaitAsync();
                    try
                    {
                        if (_db.Database.CurrentTransaction != null)
                        {
                            await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:rental-charge:" + flagshipRentalId.Value);
                            if (trialBoard) await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:mini-ticket:issuance");
                            return await SetRentItemStatusCore(rentItemId, status, sessionKey, sessionType);
                        }
                        await using var tx = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                        await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:rental-charge:" + flagshipRentalId.Value);
                        if (trialBoard) await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:mini-ticket:issuance");
                        var result = await SetRentItemStatusCore(rentItemId, status, sessionKey, sessionType);
                        if (result.Result is OkObjectResult ok && ok.Value is ApiResult<Models.Rental?> api && api.code != 0)
                        {
                            await tx.RollbackAsync();
                            _db.ChangeTracker.Clear();
                            return result;
                        }
                        await tx.CommitAsync();
                        return result;
                    }
                    finally { RentalChargeLock.Release(); }
                });
            }
            if (!trialBoard || (status != "已发放" && status != "已归还"))
                return await SetRentItemStatusCore(rentItemId, status, sessionKey, sessionType);
            if (_db.Database.CurrentTransaction != null)
            {
                await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:mini-ticket:issuance");
                return await SetRentItemStatusCore(rentItemId, status, sessionKey, sessionType);
            }
            return await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Run(_db,
                () => SetRentItemStatusCore(rentItemId, status, sessionKey, sessionType));
        }

        private async Task<ActionResult<ApiResult<Models.Rental?>>> SetRentItemStatusCore(int rentItemId,
            string status, string sessionKey, string sessionType)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            if (status != "未发放" && status != "已暂存" && status != "已发放" && status != "已归还")
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "无此状态",
                    data = null
                });
            }
            Models.RentItem? rentItem = await _db.rentItem.Include(r => r.logs).Where(r => r.id == rentItemId)
                .AsNoTracking().FirstOrDefaultAsync();
            if (rentItem == null)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "无此租赁物",
                    data = null
                });
            }
            // 异店租赁的租赁物开单时只选分类就能下单结算，但必须先录入具体的编码（带码的）或名称（无码的）才能发放
            // （2026-11-19 用户再次明确）。异店的判断：有领取门店，或租赁模式就是「异店租赁」。
            if (status == "已发放" && IsCrossShopRentItem(rentItem)
                && (rentItem.noCode ? string.IsNullOrWhiteSpace(rentItem.name) : string.IsNullOrWhiteSpace(rentItem.code)))
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "请先录入异店租赁物信息（带码的录入编码，无码的录入名称），录入后才能发放" });
            if (status == "已发放" && !string.IsNullOrWhiteSpace(rentItem.pickup_shop) && !rentItem.noCode)
            {
                var product = await _db.rentProduct.AsNoTracking().FirstOrDefaultAsync(p => rentItem.rent_product_id != null
                    ? p.id == rentItem.rent_product_id : p.barcode == rentItem.code);
                bool resumeFromStorage = (rentItem.status == "暂存" || rentItem.status == "已暂存")
                    && product?.status?.Trim() == "租赁中";
                if (product == null || product.valid != 1
                    || (!string.IsNullOrWhiteSpace(product.status) && product.status.Trim() != "正常" && !resumeFromStorage))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物已不可用，请重新录入" });
                if (!await IsCompatibleRentCategory(rentItem.category_id, product.category_id))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物分类不符，请重新录入" });
                if (rentItem.category_id != product.category_id)
                {
                    rentItem.category_id = product.category_id;
                    rentItem.class_name = (await _db.rentCategory.AsNoTracking().FirstOrDefaultAsync(c => c.id == product.category_id))?.name ?? rentItem.class_name;
                    _db.rentItem.Entry(rentItem).State = EntityState.Modified;
                }
                if (rentItem.rent_product_id == null)
                {
                    rentItem.rent_product_id = product.id;
                    _db.rentItem.Entry(rentItem).State = EntityState.Modified;
                }
            }
            // 暂存后取回是同一笔已发放租赁的继续，不是重新出租。
            bool resumingExistingRental = (rentItem.status == "暂存" || rentItem.status == "已暂存")
                && rentItem.availableLog.Any(l => l.status == "已发放");
            if (status == "已发放" && !rentItem.noCode && !resumingExistingRental
                && await new RentProductAvailability(_db).IsBlockedAsync(rentItem.rent_product_id, rentItem.code?.Trim(), DateTime.Now, rentItem.category_id))
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物当前不可用，无法发放" });
            if (status == "已发放" && !rentItem.noCode && !resumingExistingRental
                && await new RentProductAvailability(_db).IsBlockedForOpenRentalAsync(rentItem.rent_product_id, rentItem.code, DateTime.Now, DateTime.Now, rentItem.category_id))
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "租赁物已被试滑预约，无法发放" });
            if (status == "已归还" && rentItem.valid == 1 && !rentItem.noNeed && rentItem.status != "已归还")
            {
                var beforeReturn = await GetRental((int)rentItem.rental_id);
                bool lastRequired = beforeReturn.rentItems.Where(i => i.id != rentItemId && i.valid == 1 && !i.noNeed && i.status != "已更换")
                    .All(i => i.status == "已归还");
                if (lastRequired && ContinueRentRules.UsesMultiDayFromFirstDay(await ShopNameOfRentalAsync(beforeReturn)))
                {
                    string? error = await ReconcileFlagshipSameDayReturnAsync(beforeReturn, staff.id, DateTime.Now);
                    if (error != null) return Ok(new ApiResult<Models.Rental?> { code = 1, message = error });
                }
            }
            RentItemLog log = new RentItemLog()
            {
                id = 0,
                rent_item_id = rentItemId,
                status = Util.UrlDecode(status),
                staff_id = staff.id,
                valid = 1,
                create_date = DateTime.Now
            };
            await _db.rentItemLog.AddAsync(log);
            await _db.SaveChangesAsync();

            RentProduct? rentProduct = null;
            if (rentItem.rent_product_id != null)
            {
                rentProduct = await _db.rentProduct.Where(p => p.id == rentItem.rent_product_id).FirstOrDefaultAsync();
            }
            if (rentProduct != null)
            {
                if (log.status == "已发放")
                {
                    rentProduct.status = "租赁中";
                    rentProduct.update_date = DateTime.Now;
                    _db.rentProduct.Entry(rentProduct).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                else if (log.status == "已归还")
                {
                    rentProduct.status = "正常";
                    rentProduct.update_date = DateTime.Now;
                    _db.rentProduct.Entry(rentProduct).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
            }

            // 归还前的重算（旗舰店当天归还的核对）用跟踪方式读过租金明细、减免和学员卡记录，到这里都已保存。
            // 解除跟踪，否则下面把 rental 标记为已修改时，EF 会把它们再挂进返回结果，页面上的租金就成了两倍。
            foreach (var entry in _db.ChangeTracker.Entries()
                .Where(e => e.State == EntityState.Unchanged
                    && (e.Entity is Models.RentalDetail || e.Entity is Discount || e.Entity is CoachCardUse))
                .ToList())
            {
                entry.State = EntityState.Detached;
            }

            Rental rental = await GetRental((int)rentItem.rental_id);
            bool allReturned = true;
            for (int i = 0; rental.rentItems != null && i < rental.rentItems.Count; i++)
            {
                if (rental.rentItems[i].valid == 1 && rental.rentItems[i].status != "已归还"
                && rental.rentItems[i].status != "已更换" && rental.rentItems[i].noNeed == false)
                {
                    allReturned = false;
                    break;
                }
            }
            if (allReturned)
            {
                rental.settled = 1;
                rental.update_date = DateTime.Now;
                CoreDataModLog dataLog = CoreDataModLog.CreateManualLog("Rental", "settled", rental.id,
                    "归还租赁物", null, staff.id, "0", "1", "全部归还，结算租金");
                await _db.coreDataModLog.AddAsync(dataLog);
                for (int k = 0; rental.guaranties != null && k < rental.guaranties.Count; k++)
                {
                    Guaranty guaranty = rental.guaranties[k];
                    guaranty.relieve = 1;
                    guaranty.update_date = DateTime.Now;
                    _db.guaranty.Entry(guaranty).State = EntityState.Modified;
                }
                _db.rental.Entry(rental).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            if (log.status == "已发放")
            {
                rental.settled = 0;
                rental.update_date = DateTime.Now;
                for (int k = 0; rental.guaranties != null && k < rental.guaranties.Count; k++)
                {
                    Guaranty guaranty = rental.guaranties[k];
                    guaranty.relieve = 0;
                    guaranty.update_date = DateTime.Now;
                    _db.guaranty.Entry(guaranty).State = EntityState.Modified;
                }
                _db.rental.Entry(rental).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                bool hasRent = await _db.rentalDetail.AsNoTracking()
                    .AnyAsync(d => d.rental_id == rental.id && d.valid == 1 && d.charge_type == "租金");
                if (!hasRent && rental.valid == 1 && AllRequiredItemsIssued(rental))
                {
                    DateTime start = rental.start_date != null && rental.start_date.Value > DateTime.Now
                        ? rental.start_date.Value : DateTime.Now;
                    if (rental.start_date == null || rental.start_date.Value < start)
                    {
                        rental.start_date = start;
                        _db.Entry(rental).Property(r => r.start_date).IsModified = true;
                        await _db.SaveChangesAsync();
                    }
                    await SetRentalDetail(rental.id, start.Date, staff.id);
                    rental = await GetRental(rental.id);
                }
            }
            return Ok(new ApiResult<Models.Rental>()
            {
                code = 0,
                message = "",
                data = rental
            });
        }
        // 22:45 会预生成次日租金；同日最后归还时撤销预生成行并恢复原单日价格。
        // 涉及人工调整或权益核销时提示先核对，避免覆盖已处理账目。
        private async Task<string?> ReconcileFlagshipSameDayReturnAsync(Rental rental, int staffId, DateTime now)
        {
            var rows = await _db.rentalDetail.AsTracking()
                .Where(d => d.rental_id == rental.id && d.valid == 1 && d.charge_type == "租金")
                .OrderBy(d => d.rental_date).ToListAsync();
            var due = rows.Where(d => d.rental_date.Date <= now.Date).ToList();
            var future = rows.Where(d => d.rental_date.Date > now.Date).ToList();
            if (due.Count != 1 || due[0].rental_date.Date != now.Date) return null;
            var first = due[0];
            var presets = await _db.rentalPricePreset.AsNoTracking().Where(p => p.rental_id == rental.id).ToListAsync();
            bool manual = presets.Any(p => p.manual);
            if (future.Count == 0)
            {
                // 还没预生成次日租金：只有开单选了「连租价」的要恢复单日价；店员改过价的以店员为准。
                if (manual || !ContinueRentRules.IsMultiDayPreset(presets.FirstOrDefault(p => p.rent_date.Date == first.rental_date.Date))
                    || await _db.rentalBenefitDetailPreference.AsNoTracking().AnyAsync(p => p.rental_detail_id == first.id)
                    || await _db.coreDataModLog.AsNoTracking().AnyAsync(l => l.key_value == first.id
                        && (l.table_name == "rental_detail" || l.table_name == "RentalDetail" || l.table_name == "RentDetail")
                        && (l.field_name == "amount" || l.field_name == "valid" || l.field_name == "scene" || l.field_name == "rent_price_id")
                        && l.scene != ContinueRentRules.SystemContinueMemo && l.create_date >= first.create_date))
                    return null;
            }
            if (future.Any(d => d.memo != ContinueRentRules.SystemContinueMemo || d.rental_date.Date != now.Date.AddDays(1)))
                return "存在人工或多日未来租金，请先核对租金明细";
            var ids = rows.Select(d => d.id).ToList();
            if (await _db.rentalBenefitDetailPreference.AsNoTracking().AnyAsync(p => ids.Contains(p.rental_detail_id))
                || await _db.coreDataModLog.AsNoTracking().AnyAsync(l => ids.Contains(l.key_value)
                    && (l.table_name == "rental_detail" || l.table_name == "RentalDetail" || l.table_name == "RentDetail")
                    && (l.field_name == "amount" || l.field_name == "valid" || l.field_name == "scene" || l.field_name == "rent_price_id")
                    && l.scene != ContinueRentRules.SystemContinueMemo && l.create_date >= first.create_date)
                || await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == rental.order_id)
                || await _db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == rental.order_id)
                || await _db.rentalSeasonCardUse.AsNoTracking().AnyAsync(u => u.valid && ids.Contains(u.rental_detail_id))
                || await _db.punchCardUsed.AsNoTracking().AnyAsync(u => u.valid && u.order_id == rental.order_id && u.biz_type == "租赁" && u.biz_id == rental.id))
                return "租金已人工调整或核销，请先核对租金明细";
            var futureIds = future.Select(d => d.id).ToList();
            var discounts = await _db.discount.AsTracking().Where(d => d.valid == 1 && d.biz_type == "租赁"
                && d.biz_id == rental.id && d.sub_biz_id != null && futureIds.Contains(d.sub_biz_id.Value)).ToListAsync();
            if (discounts.Any(d => d.ticket_code != null)) return "次日租金已使用优惠券，请先核对租金明细";
            var firstDiscounts = await _db.discount.AsTracking().Where(d => d.valid == 1 && d.biz_type == "租赁"
                && d.biz_id == rental.id && d.sub_biz_type == "日租金" && d.sub_biz_id == first.id).ToListAsync();
            var firstUses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rental.id
                && u.sub_biz_id == first.id && u.status == CoachCardUse.StatusEffective).ToListAsync();
            if (firstDiscounts.Any(d => d.ticket_code != null) || firstUses.Count > 1
                || (firstUses.Count == 1 && (firstDiscounts.Count != 1
                    || Math.Abs(firstDiscounts[0].amount - firstUses[0].discount_amount) > 0.001)))
                return "首日租金优惠需要核对，请先处理";

            RentPrice? dayPrice = null;
            double originalAmount = first.amount;
            if (!manual)
            {
                string? dayType = presets.FirstOrDefault(p => p.rent_date.Date == first.rental_date.Date)?.day_type;
                if (string.IsNullOrWhiteSpace(dayType))
                    dayType = first.rental_date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
                dayPrice = await FindCatalogPriceAsync(rental, dayType.Trim(), "日场", RentSceneRules.Shop);
                if (dayPrice?.price == null) return "缺少门市日场价，请先核对租金明细";
                var original = await _db.coreDataModLog.AsNoTracking()
                    .Where(l => l.table_name == "rental_detail" && l.field_name == "单日基准" && l.key_value == first.id
                        && l.scene == ContinueRentRules.FlagshipSingleDayBaseline)
                    .OrderByDescending(l => l.id).Select(l => l.current_value).FirstOrDefaultAsync();
                if (original == null && first.memo == ContinueRentRules.FlagshipSingleDayMemo)
                    original = await _db.coreDataModLog.AsNoTracking()
                        .Where(l => l.table_name == "RentDetail" && l.field_name == "amount" && l.key_value == first.id
                            && l.scene == ContinueRentRules.SystemContinueMemo && l.create_date >= first.create_date)
                        .OrderBy(l => l.id).Select(l => l.prev_value).FirstOrDefaultAsync();
                if (original == null && first.memo != ContinueRentRules.FlagshipSingleDayMemo)
                    original = dayPrice.price.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (original == null) return "原单日租金记录缺失，请先核对租金明细";
                if (original != null && !double.TryParse(original, System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out originalAmount))
                    return "原单日租金无法识别，请先核对租金明细";
                if (firstUses.Count == 0 && firstDiscounts.Sum(d => d.amount) > originalAmount)
                    return "首日租金优惠超过单日租金，请先核对";
                var presetDiscount = presets.FirstOrDefault(p => p.rent_date.Date == first.rental_date.Date)?.discount ?? 0;
                if (presetDiscount > 0 && ((firstUses.Count == 1
                        && presetDiscount >= CoachCardRules.RentalDiscount(firstUses[0].mode_value, originalAmount))
                    || (firstUses.Count == 0 && rental.coach_card_id != null)))
                    return "首日预设减免与学员卡优惠需要核对";
            }

            foreach (var detail in future)
            {
                detail.valid = 0; detail.update_date = now;
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "valid", detail.id,
                    "归还租赁物", null, staffId, "1", "0", "当天归还，撤销提前续租"));
            }
            foreach (var discount in discounts)
            {
                discount.valid = 0; discount.update_date = now;
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("discount", "valid", discount.id,
                    "归还租赁物", null, staffId, "1", "0", "当天归还，撤销次日租金减免"));
            }
            var coachUses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rental.id
                && futureIds.Contains(u.sub_biz_id) && u.status == CoachCardUse.StatusEffective).ToListAsync();
            foreach (var use in coachUses)
            { use.status = CoachCardUse.StatusReversed; use.reverse_date = now; use.reverse_reason = "当天归还，撤销提前续租"; }
            if (!manual)
            {
                if (first.amount != originalAmount)
                    _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "amount", first.id,
                        "归还租赁物", null, staffId, first.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        originalAmount.ToString(System.Globalization.CultureInfo.InvariantCulture), "当天归还，恢复单日门市价"));
                first.amount = originalAmount; first.rent_price_id = dayPrice!.id; first.scene = RentSceneRules.Shop; first.update_date = now;
                if (firstUses.Count == 1)
                {
                    var use = firstUses[0];
                    var discount = firstDiscounts[0];
                    double newDiscount = CoachCardRules.RentalDiscount(use.mode_value, originalAmount);
                    _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("discount", "amount", discount.id,
                        "归还租赁物", null, staffId, discount.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                        newDiscount.ToString(System.Globalization.CultureInfo.InvariantCulture), "当天归还，按单日租金重算学员卡优惠"));
                    discount.amount = newDiscount; discount.update_date = now;
                    if (newDiscount == 0) discount.valid = 0;
                    use.base_amount = originalAmount; use.discount_amount = newDiscount;
                    if (newDiscount == 0) { use.status = CoachCardUse.StatusReversed; use.reverse_date = now; use.reverse_reason = "当天归还，单日租金无学员卡优惠"; }
                }
            }
            return null;
        }

        [NonAction]
        public async Task<Models.Rental> UpdateRental(Models.Rental rental, string scene, int? staffId, int? memberId = null)
        {
            Rental oriRental = await GetRental(rental.id);
            if (rental._filledOverTimeCharge != null && oriRental.totalOvertimeAmount != rental._filledOverTimeCharge)
            {
                DateTime? rentDate = null;
                List<Models.RentalDetail> details = oriRental.availabelRentDetails.Where(d => d.charge_type == "超时费").OrderByDescending(d => d.rental_date).ToList();
                for (int i = 0; details != null && i < details.Count; i++)
                {
                    if (rentDate == null)
                    {
                        rentDate = details[i].rental_date;
                    }
                    details[i].valid = 0;
                    details[i].update_date = DateTime.Now;
                    _db.rentalDetail.Entry(details[i]).State = EntityState.Modified;
                }
                if (rentDate == null)
                {
                    if (rental.realEndDate != null)
                    {
                        rentDate = rental.realEndDate;
                    }
                    else if (rental.realStartDate != null)
                    {
                        rentDate = rental.realStartDate;
                    }
                    else
                    {
                        rentDate = DateTime.Now;
                    }
                }
                Models.RentalDetail detail = new Models.RentalDetail()
                {
                    id = 0,
                    rental_id = rental.id,
                    rental_date = (DateTime)rentDate,
                    rent_item_id = null,
                    charge_type = "超时费",
                    rent_price_id = null,
                    amount = (double)rental._filledOverTimeCharge,
                    staff_id = staffId,
                    valid = 1,
                    create_date = DateTime.Now

                };
                await _db.rentalDetail.AddAsync(detail);
            }
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Models.Rental>(oriRental, rental, memberId, staffId, scene);
            for (int i = 0; i < logs.Count; i++)
            {
                await _db.coreDataModLog.AddAsync(logs[i]);
            }
            _db.rental.Entry(rental).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            return rental;
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<Models.RentItem>>> UpdateRentItemByStaff([FromBody] Models.RentItem rentItem, [FromQuery] string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            scene = Util.UrlDecode(scene);
            Models.RentItem item = await UpdateRentItem(rentItem, scene, staff.id, null);
            return Ok(new ApiResult<Models.RentItem>()
            {
                code = 0,
                message = "",
                data = item
            });
        }
        [NonAction]
        public async Task<Models.RentItem> UpdateRentItem(Models.RentItem rentItem, string scene, int? staffId, int? memberId)
        {
            Models.RentItem oriItem = await _db.rentItem.Where(r => r.id == rentItem.id).AsNoTracking().FirstOrDefaultAsync();
            List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Models.RentItem>(oriItem, rentItem, null, staffId, scene);
            for (int i = 0; i < logs.Count; i++)
            {
                await _db.coreDataModLog.AddAsync(logs[i]);
            }
            _db.rentItem.Entry(rentItem).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            rentItem.category = await _db.rentCategory.Where(c => c.id == rentItem.category_id).AsNoTracking().FirstOrDefaultAsync();
            rentItem.logs = await _db.rentItemLog.Where(l => l.rent_item_id == rentItem.id).Include(l => l.staff).AsNoTracking().ToListAsync();
            return rentItem;
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> UpdateRentalByStaff([FromBody] Models.Rental rental, [FromQuery] string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            scene = Util.UrlDecode(scene);
            await UpdateRental(rental, scene, staff.id, null);
            return Ok(new ApiResult<Models.Rental>()
            {
                code = 0,
                message = "",
                data = await GetRental(rental.id)
            });
        }
        [HttpPost]
        public async Task<ActionResult<ApiResult<List<Models.RentalDetail>?>>> UpdateRentalDetails([FromBody] List<Models.RentalDetail> details,
            [FromQuery] string scene, [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            scene = Util.UrlDecode(scene);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.RentalDetail>>()
                {
                    code = 1,
                    message = "",
                    data = null
                });
            }
            List<Models.RentalDetail> newDetails = new List<Models.RentalDetail>();
            for (int i = 0; i < details.Count; i++)
            {
                Models.RentalDetail detail = details[i];
                if (detail._filledDiscountAmount != detail.discountTotalAmount)
                {
                    OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
                    Models.Rental rental = await _db.rental.Where(r => r.id == detail.rental_id).AsNoTracking().FirstOrDefaultAsync();
                    if (rental == null)
                    {
                        continue;
                    }
                    await _orderHelper.UpdateSingleDiscount((int)rental.order_id, "租赁", rental.id, "日租金", detail.id,
                        (double)detail._filledDiscountAmount, staff.id, scene);
                }
                Models.RentalDetail oriDetail = await _db.rentalDetail.Where(r => r.id == details[i].id)
                    .AsNoTracking().FirstOrDefaultAsync();
                if (oriDetail == null)
                {
                    continue;
                }
                // 旧版小程序回传的明细没有 scene 字段：沿用库里原来的门市/预约，不能被冲成空（整行 Modified 会把 null 写回去）
                if (string.IsNullOrWhiteSpace(detail.scene))
                {
                    detail.scene = oriDetail.scene;
                }
                List<CoreDataModLog> logs = Util.GetUpdateDifferenceLog<Models.RentalDetail>(oriDetail, detail, null, staff.id, scene);
                _db.rentalDetail.Entry(detail).State = EntityState.Modified;
                for (int j = 0; j < logs.Count; j++)
                {
                    await _db.coreDataModLog.AddAsync(logs[j]);
                }
                await _db.SaveChangesAsync();
                newDetails.Add(detail);
            }
            return Ok(new ApiResult<List<Models.RentalDetail>>()
            {
                code = 0,
                message = "",
                data = newDetails
            });
        }

        // 按天一次性修改：当天租金 + 当天减免 + 当天超时费（按天 upsert）；
        // waived=true 时免除当天全部费用（valid 置 0、金额保留），取消勾选即恢复
        [HttpPost("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> UpdateRentalDayChargesByStaff([FromRoute] int rentalId,
            [FromQuery] int rentDetailId, [FromQuery] double rent, [FromQuery] double overtime, [FromQuery] double discount,
            [FromQuery] string scene, [FromQuery] string sessionKey, [FromQuery] bool waived = false,
            [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            scene = Util.UrlDecode(scene);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "没有权限", data = null });
            }
            Models.Rental rental = await _db.rental.Where(r => r.id == rentalId).AsNoTracking().FirstOrDefaultAsync();
            if (rental == null || rental.order_id == null)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "无此租赁", data = null });
            }
            Models.Order? order = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == rental.order_id);
            if (order == null)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "无此订单", data = null });
            }
            if (order.closed == 1)
            {
                return Ok(new ApiResult<Models.Rental?> { code = 1, message = "订单已关闭，无法修改租金明细" });
            }
            // 当天租金明细：用 id 定位（每一行的真理之源），同时也确定"当天"
            Models.RentalDetail rentDetail = await _db.rentalDetail
                .Where(d => d.id == rentDetailId && d.rental_id == rentalId).FirstOrDefaultAsync();
            if (rentDetail == null)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "无此租金明细", data = null });
            }
            // 先核对剩余天数对应的价目，避免免除成功后才发现无法完成重算。
            List<(Models.RentalDetail detail, RentPrice price, Discount? discount, CoachCardUse? coach)>? repriced = null;
            if (waived && rentDetail.valid == 1 && rentDetail.charge_type == "租金"
                && ContinueRentRules.UsesMultiDayFromFirstDay(order.shop))
            {
                var remaining = await _db.rentalDetail.AsTracking()
                    .Where(d => d.rental_id == rentalId && d.id != rentDetail.id && d.valid == 1 && d.charge_type == "租金")
                    .ToListAsync();
                string rentType = remaining.Select(d => d.rental_date.Date).Distinct().Count() >= 2 ? "多日" : "日场";
                repriced = new();
                foreach (var detail in remaining)
                {
                    var preset = await _db.rentalPricePreset.AsNoTracking()
                        .FirstOrDefaultAsync(p => p.rental_id == rentalId && p.rent_date.Date == detail.rental_date.Date);
                    if (preset?.manual == true
                        || await _db.rentalBenefitDetailPreference.AsNoTracking().AnyAsync(p => p.rental_detail_id == detail.id)
                        || await _db.coreDataModLog.AsNoTracking().AnyAsync(l => l.key_value == detail.id
                            && (l.table_name == "rental_detail" || l.table_name == "RentalDetail" || l.table_name == "RentDetail")
                            && (l.field_name == "amount" || l.field_name == "valid" || l.field_name == "scene" || l.field_name == "rent_price_id")
                            && l.scene != ContinueRentRules.SystemContinueMemo && l.create_date >= detail.create_date))
                        continue;
                    var originalPrice = detail.rent_price_id == null ? null : await _db.rentPrice.AsNoTracking()
                        .FirstOrDefaultAsync(p => p.id == detail.rent_price_id);
                    string dayType = originalPrice?.day_type ?? preset?.day_type ?? "";
                    if (string.IsNullOrWhiteSpace(dayType))
                        dayType = detail.rental_date.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday ? "周末" : "平日";
                    string priceScene = rentType == "日场" ? RentSceneRules.Shop : RentSceneRules.Normalize(detail.scene);
                    var price = await FindCatalogPriceAsync(rental, dayType.Trim(), rentType, priceScene);
                    if (price?.price == null && priceScene != RentSceneRules.Shop)
                        price = await FindCatalogPriceAsync(rental, dayType.Trim(), rentType, RentSceneRules.Shop);
                    if (price?.price == null)
                        return Ok(new ApiResult<Models.Rental?> { code = 1,
                            message = $"{detail.rental_date:yyyy-MM-dd}缺少{dayType}{rentType}租金价目，无法免除并重算" });
                    var dayDiscounts = await _db.discount.AsTracking().Where(d => d.valid == 1 && d.biz_type == "租赁"
                        && d.biz_id == rental.id && d.sub_biz_type == "日租金" && d.sub_biz_id == detail.id).ToListAsync();
                    var uses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rental.id
                        && u.sub_biz_id == detail.id && u.status == CoachCardUse.StatusEffective).ToListAsync();
                    if (dayDiscounts.Any(d => d.ticket_code != null) || uses.Count > 1
                        || (uses.Count == 1 && (dayDiscounts.Count != 1
                            || Math.Abs(dayDiscounts[0].amount - uses[0].discount_amount) > 0.001))
                        || (preset?.discount > 0 && ((uses.Count == 1 && preset.discount >= CoachCardRules.RentalDiscount(uses[0].mode_value, price.price.Value))
                            || (uses.Count == 0 && rental.coach_card_id != null)))
                        || (uses.Count == 0 && dayDiscounts.Sum(d => d.amount) > price.price.Value))
                        return Ok(new ApiResult<Models.Rental?> { code = 1, message = "剩余租金优惠需要核对，请先处理" });
                    repriced.Add((detail, price, uses.Count == 1 ? dayDiscounts[0] : null, uses.FirstOrDefault()));
                }
                if (repriced.Any(x => x.detail.amount != x.price.price.Value)
                    && (await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == order.id)
                        || await _db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == order.id)
                        || await _db.rentalSeasonCardUse.AsNoTracking().AnyAsync(s => s.order_id == order.id && s.valid)
                        || await _db.punchCardUsed.AsNoTracking().AnyAsync(p => p.order_id == order.id && p.biz_type == "租赁" && p.biz_id == rental.id && p.valid)))
                    return Ok(new ApiResult<Models.Rental?> { code = 1, message = "订单已有退款或核销记录，请先核对租金" });
            }
            var oldDailyDiscount = await _db.discount.AsNoTracking().Where(d => d.order_id == rental.order_id
                    && d.biz_type == "租赁" && d.biz_id == rental.id && d.sub_biz_type == "日租金"
                    && d.sub_biz_id == rentDetail.id && d.ticket_code == null && d.valid == 1)
                .SumAsync(d => (double?)d.amount) ?? 0;
            if (waived || Math.Round(rentDetail.amount, 2) != Math.Round(rent, 2)
                || Math.Round(oldDailyDiscount, 2) != Math.Round(discount, 2) || rentDetail.valid != 1)
            {
                var choice = await _db.rentalBenefitDetailPreference.FirstOrDefaultAsync(p => p.rental_detail_id == rentDetail.id);
                if (choice == null) { choice = new RentalBenefitDetailPreference { rental_detail_id = rentDetail.id }; _db.rentalBenefitDetailPreference.Add(choice); }
                else _db.Entry(choice).State = EntityState.Modified;
                choice.staff_id = staff.id; choice.update_date = DateTime.Now;
                await _db.SaveChangesAsync();
            }
            DateTime theDay = rentDetail.rental_date.Date;
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);

            if (waived)
            {
                // ===== 路径 A：免除当天全部费用（valid→0，金额保留）=====
                // 1) 当天租金明细
                if (rentDetail.valid == 1)
                {
                    await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "valid",
                        rentDetail.id, scene, null, staff.id, rentDetail.valid.ToString(), "0", "免除当日租金"));
                    rentDetail.valid = 0;
                    rentDetail.update_date = DateTime.Now;
                    _db.Entry(rentDetail).State = EntityState.Modified;
                    if (repriced != null)
                    {
                        foreach (var (detail, price, dayDiscount, coach) in repriced)
                        {
                            if (detail.amount != price.price.Value)
                                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "amount",
                                    detail.id, scene, null, staff.id,
                                    detail.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    price.price.Value.ToString(System.Globalization.CultureInfo.InvariantCulture), "整日免租后重算租金"));
                            detail.amount = price.price.Value;
                            detail.rent_price_id = price.id;
                            detail.scene = RentSceneRules.Normalize(price.scene);
                            detail.update_date = DateTime.Now;
                            if (coach != null && dayDiscount != null)
                            {
                                double newDiscount = CoachCardRules.RentalDiscount(coach.mode_value, price.price.Value);
                                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("discount", "amount", dayDiscount.id,
                                    scene, null, staff.id, dayDiscount.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                                    newDiscount.ToString(System.Globalization.CultureInfo.InvariantCulture), "整日免租后重算学员卡优惠"));
                                dayDiscount.amount = newDiscount; dayDiscount.update_date = DateTime.Now;
                                coach.base_amount = price.price.Value; coach.discount_amount = newDiscount;
                                if (newDiscount == 0)
                                { dayDiscount.valid = 0; coach.status = CoachCardUse.StatusReversed; coach.reverse_date = DateTime.Now; coach.reverse_reason = "免租后无学员卡优惠"; }
                            }
                        }
                    }
                    var waivedCoachUses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rental.id
                        && u.sub_biz_id == rentDetail.id && u.status == CoachCardUse.StatusEffective).ToListAsync();
                    foreach (var use in waivedCoachUses)
                    { use.status = CoachCardUse.StatusReversed; use.reverse_date = DateTime.Now; use.reverse_reason = "免除当日租金"; }
                    await _db.SaveChangesAsync();
                }
                // 2) 当天超时费（按天定位）
                Models.RentalDetail otDetailW = await _db.rentalDetail
                    .Where(d => d.rental_id == rentalId && d.rental_date.Date == theDay
                        && d.charge_type == "超时费" && d.valid == 1)
                    .OrderByDescending(d => d.id).FirstOrDefaultAsync();
                if (otDetailW != null)
                {
                    await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "valid",
                        otDetailW.id, scene, null, staff.id, otDetailW.valid.ToString(), "0", "免除当日超时费"));
                    otDetailW.valid = 0;
                    otDetailW.update_date = DateTime.Now;
                    _db.Entry(otDetailW).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                // 3) 当天减免：仅在有 valid=1 减免时才作废（避免 UpdateSingleDiscount(amount=0,无行) NRE）
                var existDiscountW = await _db.discount.Where(d => d.order_id == rental.order_id
                    && d.biz_type == "租赁" && d.biz_id == rental.id && d.sub_biz_type == "日租金"
                    && d.sub_biz_id == rentDetail.id && d.ticket_code == null && d.valid == 1)
                    .AsNoTracking().FirstOrDefaultAsync();
                if (existDiscountW != null)
                {
                    await _orderHelper.UpdateSingleDiscount((int)rental.order_id, "租赁", rental.id, "日租金",
                        rentDetail.id, 0, staff.id, scene);
                }
                Rental waivedRental = await GetRental(rentalId);
                return Ok(new ApiResult<Models.Rental?>() { code = 0, message = "", data = waivedRental });
            }

            // ===== 路径 B：正常更新 / 从免除恢复 =====
            // 1) 当天租金额 + 复活（"金额是否变" 与 "是否需复活" 相互独立）
            bool rentDirty = false;
            if (rentDetail.amount != rent)
            {
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "amount",
                    rentDetail.id, scene, null, staff.id, rentDetail.amount.ToString(), rent.ToString(), "修改租金"));
                rentDetail.amount = rent;
                rentDirty = true;
            }
            if (rentDetail.valid != 1)
            {
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "valid",
                    rentDetail.id, scene, null, staff.id, rentDetail.valid.ToString(), "1", "恢复当日租金"));
                rentDetail.valid = 1;
                rentDirty = true;
            }
            if (rentDirty)
            {
                rentDetail.update_date = DateTime.Now;
                _db.Entry(rentDetail).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            // 2) 当天减免（与现有不同才写；UpdateSingleDiscount 自带"非0复活/0作废"）
            var existDiscount = await _db.discount.Where(d => d.order_id == rental.order_id
                && d.biz_type == "租赁" && d.biz_id == rental.id && d.sub_biz_type == "日租金"
                && d.sub_biz_id == rentDetail.id && d.ticket_code == null && d.valid == 1)
                .AsNoTracking().FirstOrDefaultAsync();
            double curDiscount = existDiscount == null ? 0 : existDiscount.amount;
            if (curDiscount != discount)
            {
                await _orderHelper.UpdateSingleDiscount((int)rental.order_id, "租赁", rental.id, "日租金",
                    rentDetail.id, discount, staff.id, scene);
            }
            // 3) 当天超时费 upsert（按天：rental_id + 当天 + 超时费；不限 valid 以支持恢复）
            Models.RentalDetail otDetail = await _db.rentalDetail
                .Where(d => d.rental_id == rentalId && d.rental_date.Date == theDay && d.charge_type == "超时费")
                .OrderByDescending(d => d.id).FirstOrDefaultAsync();
            if (otDetail != null)
            {
                if (overtime <= 0)
                {
                    if (otDetail.valid == 1)
                    {
                        await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "valid",
                            otDetail.id, scene, null, staff.id, otDetail.valid.ToString(), "0", "清空超时费"));
                        otDetail.valid = 0;
                        otDetail.update_date = DateTime.Now;
                        _db.Entry(otDetail).State = EntityState.Modified;
                        await _db.SaveChangesAsync();
                    }
                }
                else
                {
                    bool otDirty = false;
                    if (otDetail.amount != overtime)
                    {
                        await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "amount",
                            otDetail.id, scene, null, staff.id, otDetail.amount.ToString(), overtime.ToString(), "修改超时费"));
                        otDetail.amount = overtime;
                        otDirty = true;
                    }
                    if (otDetail.valid != 1)
                    {
                        await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "valid",
                            otDetail.id, scene, null, staff.id, otDetail.valid.ToString(), "1", "恢复超时费"));
                        otDetail.valid = 1;
                        otDirty = true;
                    }
                    if (otDirty)
                    {
                        otDetail.update_date = DateTime.Now;
                        _db.Entry(otDetail).State = EntityState.Modified;
                        await _db.SaveChangesAsync();
                    }
                }
            }
            else if (overtime > 0)
            {
                Models.RentalDetail newOt = new Models.RentalDetail()
                {
                    id = 0,
                    rental_id = rentalId,
                    rent_item_id = null,
                    charge_type = "超时费",
                    rental_date = rentDetail.rental_date,
                    rent_price_id = null,
                    amount = overtime,
                    memo = "",
                    staff_id = staff.id,
                    valid = 1,
                    create_date = DateTime.Now
                };
                await _db.rentalDetail.AddAsync(newOt);
                await _db.SaveChangesAsync();
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental_detail", "amount",
                    newOt.id, scene, null, staff.id, "0", overtime.ToString(), "新增超时费"));
                await _db.SaveChangesAsync();
            }
            Rental updatedRental = await GetRental(rentalId);
            return Ok(new ApiResult<Models.Rental?>() { code = 0, message = "", data = updatedRental });
        }

        // 员工在订单详情页把某个 rental 设/撤「招待」。招待是派生豁免：
        // rental.entertain=true 时 totalRentalAmount→0、totalSummary 不计租金，
        // 订单应收（Order.cs 计算属性）也自动排除该 rental，无需改动 rental_detail。
        [HttpPost("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> SetRentalEntertainByStaff(
            [FromRoute] int rentalId, [FromQuery] bool entertain, [FromQuery] string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "没有权限", data = null });
            }
            scene = Util.UrlDecode(scene);
            Models.Rental rental = await _db.rental.Where(r => r.id == rentalId).FirstOrDefaultAsync();
            if (rental == null)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "无此租赁", data = null });
            }
            if (rental.entertain != entertain)
            {
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental", "entertain",
                    rental.id, scene, null, staff.id, rental.entertain.ToString(), entertain.ToString(),
                    entertain ? "设为招待" : "取消招待"));
                rental.entertain = entertain;
                rental.update_date = DateTime.Now;
                _db.rental.Entry(rental).State = EntityState.Modified;
                if (entertain)
                {
                    Models.Order sourceOrder = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == rental.order_id);
                    if (sourceOrder != null && WanlongDecemberShareService.Applies(sourceOrder) && !sourceOrder.hide
                        && !await new WanlongDecemberShareService(_db).HasSucceededAutoShareAsync(sourceOrder.id))
                    {
                        sourceOrder.hide = true;
                        _db.order.Attach(sourceOrder);
                        _db.order.Entry(sourceOrder).Property(o => o.hide).IsModified = true;
                        await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("Order", "hide", sourceOrder.id,
                            "万龙租赁设为招待", null, staff.id, "0", "1", "租赁项目设为招待，订单保持隐匿"));
                    }
                }
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<Models.Rental?>() { code = 0, message = "", data = await GetRental(rentalId) });
        }

        public class SkiRentPunchQueueResult
        {
            public List<Models.Rental> skiRentals { get; set; } = new List<Models.Rental>();
            public List<Models.RentalDetail> queue { get; set; } = new List<Models.RentalDetail>(); // 全局按 rental_date 升序
        }

        // 共享：本单所有含雪板雪鞋(装备品类代码前两位∈01双板/02单板/03双板鞋/04单板鞋)租赁物的
        // valid=1 租金 rental_detail，全局按 rental_date 升序排列（跨 rental 合并排序，修正此前
        // "每个 rental 内部排序、rental 之间按遍历顺序拼接"的细微不一致）。
        // GetRentalPunchCardInfo / UseRentalPunchCard / PreparePunchCardSale / FinalizePunchCardSale 共用同一份，
        // 保证"应核销天数"预览与"实际免除哪几天"完全对应。
        private async Task<SkiRentPunchQueueResult> BuildSkiRentPunchQueue(int orderId)
        {
            List<Models.Rental> rentals = await _db.rental
                .Where(r => r.order_id == orderId && r.valid == 1
                    && (r.appending == null || (r.appending == false && r.append_commit_time != null)))
                .Include(r => r.rentItems.Where(i => i.valid == 1)).ThenInclude(i => i.category)
                .AsNoTracking().ToListAsync();
            string[] skiPrefix = new string[] { "01", "02", "03", "04" };
            List<Models.Rental> skiRentals = rentals.Where(r => r.rentItems != null && r.rentItems.Any(it => it.category != null
                    && it.category.code != null && it.category.code.Length >= 2
                    && skiPrefix.Contains(it.category.code.Substring(0, 2)))).ToList();
            List<Models.RentalDetail> queue = new List<Models.RentalDetail>();
            if (skiRentals.Count > 0)
            {
                List<int> skiRentalIds = skiRentals.Select(r => r.id).ToList();
                queue = await _db.rentalDetail
                    .Where(d => skiRentalIds.Contains(d.rental_id) && d.charge_type == "租金" && d.valid == 1)
                    .OrderBy(d => d.rental_date).ToListAsync();
            }
            return new SkiRentPunchQueueResult { skiRentals = skiRentals, queue = queue };
        }

        // A punch replaces the net rent actually charged for a day, not the gross rent.
        private async Task<Dictionary<int, double>> PunchNetRentAsync(List<Models.RentalDetail> details)
        {
            var ids = details.Select(d => d.id).ToList();
            var discounts = await _db.discount.Where(d => d.valid == 1 && d.biz_type == "租赁"
                && d.sub_biz_type == "日租金" && d.sub_biz_id != null && ids.Contains(d.sub_biz_id.Value))
                .AsNoTracking().ToListAsync();
            return details.ToDictionary(x => x.id, x => Math.Max(0,
                x.amount - discounts.Where(d => d.biz_id == x.rental_id && d.sub_biz_id == x.id).Sum(d => d.amount)));
        }

        // 共享：从（已按日期全局排序的）队列里取前 need 条翻 valid=0，按 rental 分组写 PunchCardUsed，扣卡 punches。
        // 只改内存 + AddAsync，不调用 SaveChangesAsync——调用方负责在自己的事务边界内提交
        // （UseRentalPunchCard 单独提交；FinalizePunchCardSale 会连同 Retail/PunchCard 一起原子提交）。
        private async Task WriteOffSkiPunches(PunchCard card, List<Models.RentalDetail> queue, int need, int orderId, int staffId)
        {
            Dictionary<int, int> perRental = new Dictionary<int, int>();   // rental_id → 被免天数
            var selected = queue.Take(need).ToList();
            var selectedIds = selected.Select(d => d.id).ToList();
            var rentalIds = selected.Select(d => d.rental_id).Distinct().ToList();
            // A punch replaces the day's rent, including any discount already attached to that day.
            // Keep these changes in the caller's SaveChanges transaction, alongside the punch usage.
            var discounts = await _db.discount.Where(d => d.valid == 1 && d.biz_type == "租赁"
                && d.sub_biz_type == "日租金" && d.biz_id != null && rentalIds.Contains(d.biz_id.Value)
                && d.sub_biz_id != null && selectedIds.Contains(d.sub_biz_id.Value)).ToListAsync();
            foreach (var discount in discounts)
            {
                discount.valid = 0;
                discount.update_date = DateTime.Now;
                _db.discount.Entry(discount).State = EntityState.Modified;
            }
            var cardUses = await _db.coachCardUse.Where(u => u.biz_type == "租赁"
                && rentalIds.Contains(u.biz_id) && selectedIds.Contains(u.sub_biz_id)
                && u.status == CoachCardUse.StatusEffective).ToListAsync();
            foreach (var use in cardUses)
            {
                use.status = CoachCardUse.StatusReversed;
                use.reverse_date = DateTime.Now;
                use.reverse_reason = "次卡免除租金";
                _db.coachCardUse.Entry(use).State = EntityState.Modified;
            }
            for (int i = 0; i < need; i++)
            {
                Models.RentalDetail d = queue[i];
                d.valid = 0;
                d.update_date = DateTime.Now;
                _db.rentalDetail.Entry(d).State = EntityState.Modified;   // 全局 NoTracking，必须显式
                if (!perRental.ContainsKey(d.rental_id)) perRental[d.rental_id] = 0;
                perRental[d.rental_id] += 1;
            }
            foreach (KeyValuePair<int, int> kv in perRental)
            {
                PunchCardUsed used = new PunchCardUsed()
                {
                    card_id = card.id,
                    order_id = orderId,
                    biz_type = "租赁",
                    biz_id = kv.Key,
                    payment_id = null,
                    punch_count = kv.Value,
                    valid = true,
                    create_date = DateTime.Now
                };
                await _db.punchCardUsed.AddAsync(used);
                await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("rental", "次卡消费",
                    kv.Key, "次卡消费", null, staffId, "0", kv.Value.ToString(), "次卡免除租金"));
            }
            card.punches = (card.punches ?? 0) + need;
            card.update_date = DateTime.Now;
            _db.punchCard.Entry(card).State = EntityState.Modified;
        }

        // 次卡消费：查询会员名下租赁次卡 + 本订单含雪板雪鞋的租赁商品本次需扣次数。
        // 含雪板雪鞋 rental = rentItems.category.code 前两位 ∈ {01双板,02单板,03双板鞋,04单板鞋}。
        // 某 rental 的次卡天数 = 其 rental_detail 中 charge_type='租金' && valid=1 去重 rental_date 计数（实际计费天数）。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> GetRentalPunchCardInfo(int orderId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            if (order == null || order.member_id == null)
            {
                return Ok(new ApiResult<object>() { code = 0, message = "", data = new { cards = new object[0], skiRentals = new object[0], totalPunchNeed = 0, usedPunches = 0 } });
            }
            // 季卡（total=NULL 不限次数）暂不参与租赁次卡核销，核销语义定义后再放开。
            // 已退款的卡（is_refund）钱已经退回顾客，一律不得再参与核销
            List<PunchCard> cards = await _db.punchCard
                .Where(c => c.member_id == order.member_id && c.biz_type == "租赁" && !c.is_refund && !c.refund_pending
                    && c.total != null && c.total > (c.punches ?? 0))
                .AsNoTracking().ToListAsync();
            SkiRentPunchQueueResult q = await BuildSkiRentPunchQueue(orderId);
            var netRent = await PunchNetRentAsync(q.queue);
            List<object> skiRentals = new List<object>();
            int totalPunchNeed = 0;
            foreach (Models.Rental r in q.skiRentals)
            {
                var dateAmts = q.queue.Where(d => d.rental_id == r.id)
                    .GroupBy(d => d.rental_date.Date)
                    .Select(g => new { date = g.Key.ToString("yyyy-MM-dd"), amount = g.Sum(x => netRent[x.id]) })
                    .OrderBy(x => x.date).ToList();
                if (dateAmts.Count <= 0) continue;
                totalPunchNeed += dateAmts.Count;
                skiRentals.Add(new { rental_id = r.id, name = r.name, punchDays = dateAmts.Count, rentalDates = dateAmts });
            }
            // 该订单已核销次卡次数（已用过则前端显示「已核销 N 次」+ 复选框勾选锁定）
            List<PunchCardUsed> usedList = await _db.punchCardUsed
                .Where(u => u.order_id == orderId && u.valid).AsNoTracking().ToListAsync();
            int usedPunches = 0;
            for (int i = 0; i < usedList.Count; i++) usedPunches += usedList[i].punch_count;
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    cards = cards.Select(c => new { c.id, c.card_name, c.total, punches = c.punches ?? 0, remaining = (c.total ?? 0) - (c.punches ?? 0) }).ToList(),
                    skiRentals = skiRentals,
                    totalPunchNeed = totalPunchNeed,
                    usedPunches = usedPunches
                }
            });
        }

        public class PunchCardUseRequest
        {
            public int card_id { get; set; }
            public int punch_count { get; set; }
        }

        // 次卡核销：用指定次卡抵 punch_count 次。把订单内含雪板雪鞋 rental 的 valid=1 租金 detail
        // 按 rental_date 升序排队，逐天免除前 punch_count 条（valid=0），写 punch_card_used（每个被触及 rental 一条）+ 扣 punches。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> UseRentalPunchCard(int orderId,
            [FromBody] PunchCardUseRequest req, string sessionKey, string sessionType = "wechat_mini_openid", bool requireVerified = false)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "没有权限", data = null });
            }
            await using var benefitTransaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
            await MiniTicketTransaction.Lock(_db, "snowmeet:rental-benefit:commit");
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            if (order == null || order.member_id == null)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未找到订单/会员", data = null });
            }
            bool isNewBenefitOrder = await _db.rentalBenefitPreference.AnyAsync(p => p.order_id == orderId);
            if ((requireVerified || isNewBenefitOrder) && !order.wechat_unverified)
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "使用次卡前请先核验会员身份" });
            if (await _db.rentalBenefitSettlement.AnyAsync(s => s.order_id == orderId))
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "本单优惠已核销" });
            PunchCard card = await _db.punchCard.Where(c => c.id == req.card_id).FirstOrDefaultAsync();
            if (card == null || card.member_id != order.member_id || card.biz_type != "租赁")
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "次卡不属于该会员", data = null });
            }
            if (card.total == null)
                return Ok(new ApiResult<Models.Order?> { code = 1, message = "租赁季卡请使用自动匹配核销" });
            // 已退款的卡钱已退回顾客，不能再拿来抵租金（列表本就不返回它，这里是防御）
            if (card.is_refund || card.refund_pending)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "该次卡已退款或正在退款，不能使用", data = null });
            }
            if (req.punch_count <= 0)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "扣除次数无效", data = null });
            }
            // total=NULL 季卡不限次数，跳过剩余校验（当前列表不返回季卡，属防御）
            if (card.total != null && req.punch_count > (card.total.Value - (card.punches ?? 0)))
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "次卡剩余次数不足", data = null });
            }
            SkiRentPunchQueueResult q = await BuildSkiRentPunchQueue(orderId);
            int need = req.punch_count;
            if (need > q.queue.Count) need = q.queue.Count;   // 兜底：不超过实际可免天数
            await WriteOffSkiPunches(card, q.queue, need, orderId, staff.id);
            await _db.SaveChangesAsync();
            await benefitTransaction.CommitAsync();
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order updated = await _orderH.GetOrder(orderId);
            return Ok(new ApiResult<Models.Order?>() { code = 0, message = "", data = updated });
        }

        // 次卡/季卡类商品的权威识别方式：category_code 命中 category 表里 biz_type/name 匹配的那一行的 code
        // （code 是人工维护、不随 category_id 自增变化的稳定值）。不再用 product.type 字符串判定——
        // type 字段仍保留写入供其它场景兼容，但查询过滤一律走这里。
        // createIfMissing=false：找不到该 category 行时返回 null，调用方必须显式处理"找不到"
        //（绝不能把 null 传进 Where 里当成"category_code 为空"去匹配，那会误伤所有还没设置 category_code 的无关商品）。
        // createIfMissing=true：找不到就自动新建一行（养护/租赁 × 次卡/季卡 4 种组合首次在商品维护页
        // 新建商品时兜底建分类，code 一经生成永久稳定，后续同组合直接复用，不会重复创建）。
        [NonAction]
        private async Task<string> ResolveCardCategoryCode(string bizType, string cardType, bool createIfMissing, int? staffId)
        {
            string code = await _db.category
                .Where(c => c.biz_type == bizType && c.name == cardType && c.valid == 1)
                .Select(c => c.code).FirstOrDefaultAsync();
            if (!string.IsNullOrEmpty(code))
            {
                return code;
            }
            if (!createIfMissing)
            {
                return null;
            }
            // 数字两段式编码，与人工已建的 3 条分类对齐：租赁=01/养护=02，次卡=01/季卡=02
            // （租赁次卡=0101、养护次卡=0201、养护季卡=0202 均已由人工建好；这里只会在还没
            // 建过的组合——目前是「租赁季卡」=0102——首次使用时兜底自动创建，同规则续号）。
            string bizToken = bizType == "养护" ? "02" : "01";
            string cardToken = cardType == "季卡" ? "02" : "01";
            Category newCategory = new Category()
            {
                id = 0,
                biz_type = bizType,
                name = cardType,
                code = bizToken + cardToken,
                valid = 1,
                hide = 0,
                on_shelves = 1,
                sort = 100
            };
            await _db.category.AddAsync(newCategory);
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "category",
                field_name = null,
                key_value = 0,
                scene = "自动创建次卡/季卡分类",
                member_id = null,
                staff_id = staffId,
                prev_value = null,
                current_value = newCategory.code,
                trace_id = 0,
                is_manual = 1,
                manual_memo = bizType + cardType
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return newCategory.code;
        }

        [NonAction]
        private async Task<string> ResolveNextCardCategoryCode(string bizType)
        {
            return await ResolveCardCategoryCode(bizType, "次卡", false, null);
        }

        // 富文本简介 → 纯文本摘要。商品维护页的「简介」是 <editor> 产出的 HTML，列表卡片那一行小字
        // 不能直接塞 HTML（会露标签），统一在服务端剥好再下发，保证各顾客端页面摘要口径一致。
        [NonAction]
        private static string StripHtmlToPlainText(string html, int maxLen)
        {
            if (string.IsNullOrWhiteSpace(html))
            {
                return "";
            }
            string text = System.Text.RegularExpressions.Regex.Replace(html, "<[^>]+>", " ");
            text = System.Net.WebUtility.HtmlDecode(text);
            // .NET 的 \s 等价于 [\f\n\r\t\v\x85\p{Z}]，\p{Z} 已含 U+00A0（&nbsp; 解码后就是它），
            // 富文本编辑器爱产的不间断空格在这里会被一并压掉，不需要额外单独替换
            text = System.Text.RegularExpressions.Regex.Replace(text, @"\s+", " ").Trim();
            if (maxLen > 0 && text.Length > maxLen)
            {
                text = text.Substring(0, maxLen) + "…";
            }
            return text;
        }

        // 次卡/季卡商品下发给顾客端的统一视图。名称/价格/次数/门店/图片/简介**全部来自 product 表**——
        // 顾客端不得再自己拼任何商品文案（首页那行简介一度硬编码在 punchcard_shop.js 里，
        // 商品维护页编的 content 和图片根本没传到顾客端，改了后台顾客也看不到变化）。
        /// <summary>
        /// shop_list 整表拿成 id → 店名 字典。表只有 7 行，比在循环里逐个查划算。
        /// </summary>
        [NonAction]
        private async Task<Dictionary<int, string>> GetShopNameMap()
        {
            return (await _db.shop.AsNoTracking().ToListAsync())
                .ToDictionary(x => x.id, x => (x.name ?? "").Trim());
        }

        /// <summary>
        /// 商品的收款归属门店名，取自 shop_id 关联的 shop_list——2026-08-19 起是唯一来源。
        /// 原来的 product.shop 自由文本列已随该次改造删除（同一个店存过"万龙"和"万龙服务中心"）。
        /// 这个名字要写进 order.shop，再由 GetMchId 按子串判定选微信商户号，错不得。
        /// </summary>
        [NonAction]
        private static string ResolveProductShopName(Product p, Dictionary<int, string> shopById)
        {
            if (p == null)
            {
                return "";
            }
            return (p.shop_id != null && shopById.ContainsKey((int)p.shop_id))
                ? shopById[(int)p.shop_id] : "";
        }

        [NonAction]
        private object BuildPunchCardProductView(Product p, string bizType, string cardType,
            Dictionary<int, string> shopById)
        {
            ProductImage headImage = p.images == null ? null
                : p.images.Where(i => i.valid == 1).OrderBy(i => i.sort).ThenBy(i => i.id).FirstOrDefault();
            bool isSeason = cardType == "季卡";
            return new
            {
                p.id,
                p.name,
                p.sale_price,
                punch_total = isSeason ? null : p.punch_total,   // 季卡不限次数，次数字段对它无意义
                shop = ResolveProductShopName(p, shopById),
                shopId = p.shop_id,
                bizType = bizType,
                cardType = cardType,
                isSeason = isSeason,
                content = p.content,                             // 富文本简介原文，详情页 rich-text 渲染
                intro = StripHtmlToPlainText(p.content, 60),     // 纯文本摘要，首页卡片一行简介
                usageRules = p.usage_rules,                      // 富文本使用规则；空则顾客端回退默认规则
                careProjectCount = p.care_project_count,         // 养护次卡：1=单项 / 2=双项，非养护次卡为 null
                imageUrl = headImage == null ? null : headImage.imageUrl
            };
        }

        // 次卡/季卡商品目录：某个 biz_type 下的卡类 SKU（category_code 命中 category.biz_type==bizType &&
        // name==cardType，已上架且有效）。bizType 默认"租赁"、cardType 默认"次卡"，兼容退押金卖卡弹窗等
        // 只买租赁次卡的现有调用方；cardType 传 "all" 则返回该 bizType 下 次卡+季卡 的合并列表
        // （顾客自助购买首页用，季卡也能自助买）。会话级即可，无需 staff 权限。
        // shop 参数保留只为兼容既有调用方的 URL，**不参与过滤**：卡是全店通用的，
        // 收款归属门店只表示钱进哪个门店账户（详见方法体内说明）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardProducts(string? shop, string sessionKey = "",
            string bizType = "租赁", string cardType = "次卡")
        {
            // ⚠️ 「要全部卡类」必须用显式哨兵 all，不能靠传空串：
            // ASP.NET Core 对「查询串里参数存在但值为空」（?cardType=）的可选参数会**回落到默认值**，
            // 也就是 cardType 变回 "次卡"，判空分支根本执行不到——顾客购买页因此只显示次卡、季卡消失。
            List<string> cardTypes = (string.IsNullOrWhiteSpace(cardType)
                    || cardType.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
                ? new List<string>() { "次卡", "季卡" }
                : new List<string>() { cardType.Trim() };
            Dictionary<int, string> shopById = await GetShopNameMap();
            List<object> result = new List<object>();
            foreach (string ct in cardTypes)
            {
                string catCode = await ResolveCardCategoryCode(bizType, ct, false, null);
                if (string.IsNullOrEmpty(catCode))
                {
                    continue;
                }
                var q = _db.product.Where(p => p.category_code == catCode && p.valid == 1 && p.on_shelves == 1);
                // 次卡没配总次数就发不出卡，不允许上架销售；季卡不限次数、punch_total 本就恒空，不参与该过滤
                if (ct != "季卡")
                {
                    q = q.Where(p => p.punch_total != null);
                }
                // ⚠️ 不按门店过滤。商品的门店（shop_id）是「购买款项收到哪个门店账户」的归属属性
                // （决定下单时 order.shop → GetMchId 选哪个微信商户号），**不代表限制在哪个门店使用**。
                // 卡买到手全店通用，所以任何门店的目录都要列出全部卡种；
                // 早先这里按 shop 过滤是把它误当成「适用门店」了。
                List<Product> products = await q.Include(p => p.images).ThenInclude(i => i.uploadFile)
                    .OrderBy(p => p.sort).ThenBy(p => p.id).AsNoTracking().ToListAsync();
                foreach (Product p in products)
                {
                    result.Add(BuildPunchCardProductView(p, bizType, ct, shopById));
                }
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = result });
        }

        // 次卡/季卡商品·单条查询（顾客端详情页用）：只按 productId 查，自己反查该商品属于哪个
        // biz_type/card_type 组合，不要求调用方传 bizType——详情页可能从首页跳进来、也可能从分享或
        // 扫码直接进来。（原详情页是在"租赁次卡"列表里按 id 找商品，养护卡点进去必然报"商品不存在"。）
        [HttpGet("{productId}")]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardProduct(int productId, string sessionKey = "")
        {
            Product p = await _db.product.Include(x => x.images).ThenInclude(i => i.uploadFile)
                .Where(x => x.id == productId && x.valid == 1 && x.on_shelves == 1)
                .AsNoTracking().FirstOrDefaultAsync();
            Category cat = (p == null || string.IsNullOrEmpty(p.category_code)) ? null
                : await _db.category.Where(c => c.code == p.category_code && c.valid == 1
                    && (c.name == "次卡" || c.name == "季卡")).AsNoTracking().FirstOrDefaultAsync();
            if (cat == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "商品不存在或已下架", data = null });
            }
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = BuildPunchCardProductView(p, cat.biz_type, cat.name, await GetShopNameMap())
            });
        }

        // 次卡/季卡商品管理·列表（店长/管理员 title_level≥200）：不过滤 valid/on_shelves，管理页要能看到已下架的行。
        // bizType/cardType 都传时按单一组合查；都不传时遍历 养护/租赁 × 次卡/季卡 4 种组合合并返回，
        // 每行附带 bizType/cardType 供列表页筛选/打标签。缺失的组合直接跳过（GET 不应有建分类的副作用）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetAllPunchCardProducts(string sessionKey,
            string sessionType = "wechat_mini_openid", string bizType = null, string cardType = null)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            List<(string bizType, string cardType)> combos;
            if (!string.IsNullOrEmpty(bizType) && !string.IsNullOrEmpty(cardType))
            {
                combos = new List<(string, string)>() { (bizType, cardType) };
            }
            else
            {
                combos = new List<(string, string)>()
                {
                    ("养护", "次卡"), ("养护", "季卡"), ("租赁", "次卡"), ("租赁", "季卡")
                };
            }
            Dictionary<int, string> shopByIdAll = await GetShopNameMap();
            List<object> result = new List<object>();
            foreach (var combo in combos)
            {
                string catCode = await ResolveCardCategoryCode(combo.bizType, combo.cardType, false, null);
                if (string.IsNullOrEmpty(catCode))
                {
                    continue;
                }
                // 不过滤 on_shelves（管理页要能看到已下架的行），但要过滤 valid——
                // valid=0 是「已删除」，删完还留在列表里等于没删
                List<Product> products = await _db.product.Include(p => p.images)
                    .Where(p => p.category_code == catCode && p.valid == 1)
                    .OrderByDescending(p => p.id)
                    .AsNoTracking().ToListAsync();
                foreach (Product p in products)
                {
                    ProductImage headImage = p.images.Where(i => i.valid == 1).OrderBy(i => i.sort).FirstOrDefault();
                    result.Add(new
                    {
                        p.id,
                        p.name,
                        p.sale_price,
                        p.punch_total,
                        p.care_project_count,   // 养护次卡：1=单项 / 2=双项
                        shop = ResolveProductShopName(p, shopByIdAll),
                        shopId = p.shop_id,
                        p.valid,
                        p.on_shelves,
                        imageUrl = headImage == null ? null : headImage.image_url,
                        bizType = combo.bizType,
                        cardType = combo.cardType
                    });
                }
            }
            return Ok(new ApiResult<object>() { code = 0, message = "", data = result });
        }

        // 次卡/季卡商品管理页新建/编辑时用来回填 category_code（该商品分类当前的稳定 code 值，人工维护、
        // 不随 category_id 自增变化）。staff≥200，同 GetAllPunchCardProducts 权限档。找不到分类会自动
        // 创建（养护/租赁 × 次卡/季卡 4 种组合首次使用时兜底建分类，code 一经生成永久稳定）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardCategoryCode(string sessionKey,
            string sessionType = "wechat_mini_openid", string bizType = "租赁", string cardType = "次卡")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            string catCode = await ResolveCardCategoryCode(bizType, cardType, true, staff.id);
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { categoryCode = catCode } });
        }

        // 次卡/季卡商品·删除（软删除，valid=0）。staff≥200，同商品维护页权限档。
        // 不物理删行：已售出的 retail.product_id、已发出的 punch_card 都还引用它，删行会让历史订单查不到商品。
        // 删除后该商品从 顾客端目录 / 发卡预设 / 管理列表 三处一起消失（它们都过滤 valid=1），
        // 但**已经发出去的卡不受影响**——卡上的名称/次数是发卡时复制过去的，不依赖商品行还在不在。
        [HttpGet("{productId}")]
        public async Task<ActionResult<ApiResult<object>>> DeletePunchCardProduct(int productId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            Product p = await _db.product.Where(x => x.id == productId).FirstOrDefaultAsync();
            // 只允许删卡类商品，别让这个接口变成通用的商品删除入口
            Category cat = (p == null || string.IsNullOrEmpty(p.category_code)) ? null
                : await _db.category.Where(c => c.code == p.category_code && c.valid == 1
                    && (c.name == "次卡" || c.name == "季卡")).AsNoTracking().FirstOrDefaultAsync();
            if (cat == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "商品不存在", data = null });
            }
            if (p.valid == 0)
            {
                // 幂等：重复删除按成功返回，前端不用区分处理
                return Ok(new ApiResult<object>() { code = 0, message = "", data = new { id = p.id } });
            }
            p.valid = 0;
            p.update_date = DateTime.Now;
            // 全局 QueryTrackingBehavior.NoTracking：查出来的实体不被跟踪，
            // 不显式标记 Modified 的话 SaveChanges 会静默什么都不写
            _db.product.Entry(p).State = EntityState.Modified;
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "product",
                field_name = "valid",
                key_value = p.id,
                scene = "删除次卡商品",
                member_id = null,
                staff_id = staff.id,
                prev_value = "1",
                current_value = "0",
                trace_id = 0,
                is_manual = 1,
                manual_memo = cat.biz_type + cat.name + "：" + p.name
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { id = p.id } });
        }

        // 我的次卡：解析会话对应的会员本人，列出其名下租赁次卡（顾客自助购买页用，member_id 不由调用方传入）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMyPunchCards(string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            // 不按 biz_type 过滤：顾客自助可以买养护卡，只查"租赁"会让买到的养护卡在「我的次卡」里凭空消失。
            // biz_type 随行下发，前端负责打标签区分租赁/养护。
            List<PunchCard> cards = await _db.punchCard
                .Where(c => c.member_id == member.id)
                .OrderByDescending(c => c.id).AsNoTracking().ToListAsync();
            // 已退款的卡照样列出来（只是标记 isRefund，前端置灰显示「已退款」）——退过款的卡凭空消失，
            // 顾客会以为卡丢了；留着并标明状态才对得上他的认知
            var data = cards.Select(c => new
            {
                c.id,
                c.card_name,
                c.biz_type,
                c.total,
                punches = c.punches ?? 0,
                remaining = c.total == null ? (int?)null : c.total - (c.punches ?? 0),
                isSeason = c.total == null,
                isRefund = c.is_refund,
                isRefundPending = c.refund_pending,
                // 开卡日期在服务端格式化好下发，与使用明细页 createDateStr 同一口径，
                // 免得各端各自解析 ISO 串（iOS 对 new Date('yyyy-MM-dd HH:mm') 挑食）
                createDateStr = c.create_date.ToString("yyyy-MM-dd")
            }).ToList();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = data });
        }

        // 顾客自助购买次卡·前置校验：本人有没有验证过手机号。
        // 微信小程序里 getPhoneNumber 只能由 <button open-type="getPhoneNumber"> 直接触发、JS 无法程序调起，
        // 所以前端必须**在点购买之前**就知道要不要把按钮渲染成授权按钮，不能等下单报错再补。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> CheckMyPunchCardPurchase(string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            bool hasCell = member != null && !string.IsNullOrWhiteSpace(member.cell);
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { hasCell = hasCell }
            });
        }

        // 顾客自助购买次卡·下单。
        // ⚠️ 不能复用 Order/PlaceOrder —— 它开头是这么分流的：
        //     if (staff != null && staff.title_level >= 100)  order.staff_id = staff.id;
        //     else if (member != null && order.member_id == null)  order.member_id = member.id;
        //   是 if/else：只要下单的人本身是店员（店员也会用小程序给自己买卡），就只写 staff_id、
        //   member_id 一直是 null，订单没有归属会员，后面"这单是不是我的"全都判不了。
        //   又不能把它改成"总是填 member_id"——店员给散客开单时 member_id 本来就该空，
        //   填上会把散客单错记到店员自己名下。所以顾客自助单独走这条，订单必归属购买人。
        // 商品、价格、数量全部服务端校验/现算，不接受前端传金额。
        [HttpGet("{productId}")]
        public async Task<ActionResult<ApiResult<object>>> PlaceMyPunchCardOrder(int productId, int quantity,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            if (quantity < 1 || quantity > 9)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "购买数量不正确", data = null });
            }
            // 必须验证过手机号才能买卡：卡是记名资产（只能本人核销），没手机号后续既联系不上顾客、
            // 也无法在线下核对身份。前端会先弹微信授权，这里是服务端兜底——前端判断能绕过。
            if (string.IsNullOrWhiteSpace(member.cell))
            {
                return Ok(new ApiResult<object>() { code = 1, message = "请先验证手机号", data = null });
            }
            Product p = await _db.product.Where(x => x.id == productId && x.valid == 1 && x.on_shelves == 1)
                .AsNoTracking().FirstOrDefaultAsync();
            Category cat = (p == null || string.IsNullOrEmpty(p.category_code)) ? null
                : await _db.category.Where(c => c.code == p.category_code && c.valid == 1
                    && (c.name == "次卡" || c.name == "季卡")).AsNoTracking().FirstOrDefaultAsync();
            if (cat == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "商品不存在或已下架", data = null });
            }
            if (cat.name == "次卡" && p.punch_total == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "商品未配置次数，暂不可购买", data = null });
            }
            // 收款归属门店：订单落在这个店下，GetMchId 据此选微信商户号、
            // GenerateOrderCode 据此取订单号前缀，也就是这笔钱进哪个门店的账。
            // 它**不限制卡在哪儿使用**（卡全店通用），但没有它就不知道该收到谁的账上，所以必填。
            //
            // 2026-08-19 起认 product.shop_id 关联 shop_list，不再抄 product.shop 那个自由文本列
            // （同一个店存过"万龙"和"万龙服务中心"两种写法）。写进 order.shop 的仍是店名，
            // 只是来源换成了主数据。
            Models.Shop payShop = p.shop_id == null ? null
                : await _db.shop.AsNoTracking().FirstOrDefaultAsync(x => x.id == p.shop_id);
            if (payShop == null || string.IsNullOrWhiteSpace(payShop.name))
            {
                return Ok(new ApiResult<object>() { code = 1, message = "该商品未设置收款门店，暂不支持购买", data = null });
            }
            double amount = Math.Round(p.sale_price * quantity, 2);
            Models.Order order = new Models.Order()
            {
                id = 0,
                type = "零售",
                shop = payShop.name.Trim(),
                member_id = member.id,   // ← 自助购买：订单归属购买人本人
                staff_id = null,
                recepting = 0,
                valid = 1,
                is_test = 0,
                total_amount = amount,
                paying_amount = amount,
                biz_date = DateTime.Now,
                create_date = DateTime.Now
            };
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            await _orderH.GenerateOrderCode(order);
            await _db.order.AddAsync(order);
            await _db.SaveChangesAsync();
            for (int i = 0; i < quantity; i++)
            {
                Retail retail = new Retail()
                {
                    id = 0,
                    order_id = order.id,
                    product_id = p.id,
                    sale_price = p.sale_price,
                    deal_price = p.sale_price,
                    // order_type 是 DB NOT NULL 列，新建 Retail 必须显式给值（踩过 NULL 插入报错）
                    order_type = "普通",
                    retail_type = cat.biz_type + "卡类",
                    valid = 1,
                    create_date = DateTime.Now
                };
                await _db.retail.AddAsync(retail);
            }
            CoreDataModLog log = new CoreDataModLog()
            {
                id = 0,
                table_name = "Order",
                field_name = "OrderState",
                key_value = order.id,
                scene = "顾客自助购买次卡",
                member_id = member.id,
                staff_id = null,
                prev_value = null,
                current_value = Models.Order.OrderStatus.待支付.ToString(),
                trace_id = 0,
                is_manual = 1
            };
            await _db.coreDataModLog.AddAsync(log);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { orderId = order.id, orderCode = order.code, amount = amount, quantity = quantity }
            });
        }

        // 顾客自助购买次卡·确认页数据：订单里买了什么、几张、多少钱，外加商品的简介和使用规则，
        // 让顾客在真正掏钱之前能核对清楚（尤其是使用规则）。金额一律服务端从 retail 行现算，
        // 不接受前端传数字。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> GetMyPunchCardOrder(int orderId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            // 归属校验：顾客只能看自己的订单，orderId 是前端传的
            if (order == null || order.valid != 1 || order.member_id != member.id)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单不存在", data = null });
            }
            List<Retail> retails = await _db.retail.Where(r => r.order_id == orderId && r.valid == 1)
                .AsNoTracking().ToListAsync();
            if (retails.Count == 0 || retails[0].product_id == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单内容异常", data = null });
            }
            Product p = await _db.product.Include(x => x.images).ThenInclude(i => i.uploadFile)
                .Where(x => x.id == retails[0].product_id).AsNoTracking().FirstOrDefaultAsync();
            Category cat = (p == null || string.IsNullOrEmpty(p.category_code)) ? null
                : await _db.category.Where(c => c.code == p.category_code && c.valid == 1
                    && (c.name == "次卡" || c.name == "季卡")).AsNoTracking().FirstOrDefaultAsync();
            if (cat == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单内容异常", data = null });
            }
            double amount = 0;
            for (int i = 0; i < retails.Count; i++)
            {
                amount += retails[i].deal_price;
            }
            amount = Math.Round(amount, 2);
            double paid = await _db.orderPayment
                .Where(op => op.order_id == orderId && op.valid == 1
                    && op.status == OrderPayment.PaymentStatus.支付成功.ToString())
                .SumAsync(op => (double?)op.amount) ?? 0;
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    orderId = order.id,
                    orderCode = string.IsNullOrEmpty(order.code) ? ("#" + order.id) : order.code,
                    quantity = retails.Count,
                    amount = amount,
                    paidAmount = Math.Round(paid, 2),
                    paid = Math.Round(paid, 2) >= amount,   // 已付清则确认页只显示结果、不再给支付按钮
                    closed = order.closed == 1,
                    product = BuildPunchCardProductView(p, cat.biz_type, cat.name, await GetShopNameMap())
                }
            });
        }

        // 顾客自助购买次卡·发起微信支付：给自己的订单建一笔待支付的微信支付单，返回 paymentId，
        // 前端接着调现成的 Order/WechatPayByOrderPayment 换预支付参数再 wx.requestPayment。
        // ⚠️ 不能复用 Order/GetWepayPayment——那是店员开单收银用的，内部直接取 staff.id，
        // 顾客会话拿不到 staff 会 NRE；而且它会把订单上其它待支付单一并作废，语义也不对。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> StartMyPunchCardPayment(int orderId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            Models.Order order = await _db.order.Where(o => o.id == orderId).AsNoTracking().FirstOrDefaultAsync();
            if (order == null || order.valid != 1 || order.member_id != member.id)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单不存在", data = null });
            }
            if (order.closed == 1)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单已关闭", data = null });
            }
            // 同 PlaceMyPunchCardOrder 的手机号门槛，这里再拦一道：
            // 立规矩之前建的旧订单可能还没验手机号，别让它们绕过去付款
            if (string.IsNullOrWhiteSpace(member.cell))
            {
                return Ok(new ApiResult<object>() { code = 1, message = "请先验证手机号", data = null });
            }
            List<Retail> retails = await _db.retail.Where(r => r.order_id == orderId && r.valid == 1)
                .AsNoTracking().ToListAsync();
            double amount = 0;
            for (int i = 0; i < retails.Count; i++)
            {
                amount += retails[i].deal_price;
            }
            amount = Math.Round(amount, 2);
            if (amount <= 0)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单金额异常", data = null });
            }
            double paid = await _db.orderPayment
                .Where(op => op.order_id == orderId && op.valid == 1
                    && op.status == OrderPayment.PaymentStatus.支付成功.ToString())
                .SumAsync(op => (double?)op.amount) ?? 0;
            if (Math.Round(paid, 2) >= amount)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "订单已支付", data = null });
            }
            // 复用已有的待支付单：顾客反复退出/进入确认页不该攒出一堆待支付记录，
            // 金额对得上就直接接着用（金额变了说明订单变了，作废重建）
            OrderPayment payment = await _db.orderPayment
                .Where(op => op.order_id == orderId && op.valid == 1
                    && op.status == OrderPayment.PaymentStatus.待支付.ToString()
                    && op.pay_method == "微信支付")
                .OrderByDescending(op => op.id).FirstOrDefaultAsync();
            if (payment != null && Math.Round(payment.amount, 2) != amount)
            {
                payment.valid = 0;
                payment.update_date = DateTime.Now;
                _db.orderPayment.Entry(payment).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                payment = null;
            }
            if (payment == null)
            {
                TenpayController _tenHelper = new TenpayController(_db, _oriConfig, _httpContextAccessor);
                payment = new OrderPayment()
                {
                    id = 0,
                    order_id = order.id,
                    amount = amount,
                    staff_id = null,          // 顾客自助，没有经手店员
                    member_id = member.id,
                    pay_method = "微信支付",
                    mch_id = _tenHelper.GetMchId(order),
                    create_date = DateTime.Now
                };
                await _db.orderPayment.AddAsync(payment);
                CoreDataModLog log = new CoreDataModLog()
                {
                    id = 0,
                    table_name = "Order",
                    field_name = "OrderState",
                    key_value = order.id,
                    scene = "顾客自助购买次卡",
                    member_id = member.id,
                    staff_id = null,
                    prev_value = null,
                    current_value = Models.Order.OrderStatus.待支付.ToString(),
                    trace_id = 0,
                    is_manual = 1
                };
                await _db.coreDataModLog.AddAsync(log);
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { paymentId = payment.id, amount = amount }
            });
        }

        private class PunchCardUsageView
        {
            public object card { get; set; }
            public int usedTotal { get; set; }
            public object usages { get; set; }
        }

        // 共享：把一张次卡的核销记录组装成前端要的形状（卡片摘要 + 按订单汇总的明细 + 合计）。
        // punch_card_used 是"每条 rental / 每件 care 一行"的粒度，同一订单可能有多行，
        // 所以按 order_id 汇总 punch_count 后再回填订单号和业务日期。
        // 顾客侧 GetMyPunchCardUsages 与店员侧 GetPunchCardUsagesByStaff 共用这一份——
        // 两者只是「谁有权看这张卡」的判断不同，展示口径必须完全一致。
        [NonAction]
        private async Task<PunchCardUsageView> BuildPunchCardUsageView(PunchCard card)
        {
            var grouped = await _db.punchCardUsed.Where(u => u.card_id == card.id && u.valid)
                .GroupBy(u => u.order_id)
                .Select(g => new
                {
                    orderId = g.Key,
                    punchCount = g.Sum(x => x.punch_count),
                    usedDate = g.Max(x => x.create_date)
                })
                .AsNoTracking().ToListAsync();
            List<int> orderIds = grouped.Select(g => g.orderId).ToList();
            var orders = await _db.order.Where(o => orderIds.Contains(o.id))
                .Select(o => new { o.id, o.code, o.biz_date, o.type })
                .AsNoTracking().ToListAsync();
            var usages = grouped.Select(g =>
            {
                var o = orders.Where(x => x.id == g.orderId).FirstOrDefault();
                return new
                {
                    orderId = g.orderId,
                    // 未生成正式订单号的历史数据回退显示内部 id，与订单卡片一贯口径一致
                    orderCode = (o == null || string.IsNullOrEmpty(o.code)) ? ("#" + g.orderId) : o.code,
                    orderType = o == null ? "" : o.type,
                    bizDate = o == null ? (DateTime?)null : o.biz_date,
                    // 日期在服务端格式化好，免得各端各自解析 ISO 串（iOS 对 new Date('yyyy-MM-dd HH:mm') 挑食）
                    bizDateStr = o == null ? "" : o.biz_date.ToString("yyyy-MM-dd HH:mm"),
                    punchCount = g.punchCount
                };
            })
            .OrderByDescending(u => u.bizDate ?? DateTime.MinValue).ThenByDescending(u => u.orderId).ToList();
            int usedTotal = 0;
            for (int i = 0; i < usages.Count; i++)
            {
                usedTotal += usages[i].punchCount;
            }

            // 历史数据纠偏：以 punch_card_used 明细汇总作为真值。
            // 2026-07-30 修过一次「发卡即核销」双扣 bug，存量卡可能出现 punches 比实际核销合计偏大。
            // 这里在读取使用明细时自动回正，避免继续展示错误的“剩余次数”。
            if (card.total != null && (card.punches ?? 0) != usedTotal)
            {
                PunchCard trackedCard = await _db.punchCard.Where(c => c.id == card.id).FirstOrDefaultAsync();
                if (trackedCard != null)
                {
                    trackedCard.punches = usedTotal;
                    trackedCard.update_date = DateTime.Now;
                    _db.punchCard.Entry(trackedCard).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                }
                card.punches = usedTotal;
            }

            int? remaining = card.total == null ? (int?)null : card.total.Value - (card.punches ?? 0);
            return new PunchCardUsageView()
            {
                card = new
                {
                    card.id,
                    card.card_name,
                    card.biz_type,
                    card.total,
                    punches = card.punches ?? 0,
                    remaining = remaining,
                    isSeason = card.total == null,
                    isRefund = card.is_refund,
                    isRefundPending = card.refund_pending,
                    // 季卡绑定装备：管理后台明细页可改品牌/长度
                    card.equip_type,
                    card.equip_brand,
                    card.equip_scale,
                    card.equip_serial,
                    // 购买/开卡时间：管理后台要显示到分钟，顾客端只用到日期，各取所需
                    createDateStr = card.create_date.ToString("yyyy-MM-dd"),
                    createTimeStr = card.create_date.ToString("yyyy-MM-dd HH:mm")
                },
                // 这里的合计取自核销明细本身，和 punch_card.punches 是两个来源，
                // 对不上就说明有历史数据没走 punch_card_used（见 2026-06-26 的回补脚本）
                usedTotal = usedTotal,
                usages = usages
            };
        }

        // 我的次卡·使用明细（顾客侧）：这张卡被哪些订单核销过，每单核销了几次。
        // ⚠️ 必须校验卡属于会话本人：cardId 是前端传的，不校验就能改个数字看别人的核销记录。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetMyPunchCardUsages(int cardId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            PunchCard card = await _db.punchCard.Where(c => c.id == cardId && c.member_id == member.id)
                .AsNoTracking().FirstOrDefaultAsync();
            if (card == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "次卡不存在", data = null });
            }
            PunchCardUsageView view = await BuildPunchCardUsageView(card);
            // 退款可行性由服务端判定并下发（前端不自己拼规则）：详情页据此决定显示「申请退款」按钮、
            // 「请联系店员」提示，还是什么都不显示。与真正执行退款走同一份 EvaluatePunchCardRefund。
            PunchCardRefundEval refundEval = await EvaluatePunchCardRefund(card, member.id);
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    view.card,
                    refund = new
                    {
                        isRefund = card.is_refund,
                        canRefund = refundEval.canRefund,
                        contactStaff = refundEval.contactStaff,
                        blockReason = refundEval.blockReason,
                        refundAmount = refundEval.refundAmount
                    },
                    view.usedTotal,
                    view.usages
                }
            });
        }

        // 卡类产品销售列表（管理后台，staff≥200）：倒序列出已卖出/发出的次卡与季卡。
        // 销售方式按「卡是怎么来的」判定：
        //   · source_retail_id 为空            → 赠送（店员 GrantPunchCard 白送，或历史数据）
        //   · 关联零售行挂在租赁订单上          → 随订单购买（退押金时加购，FinalizePunchCardSale）
        //   · 其余（挂在零售订单上）            → 顾客自助购买（PlaceMyPunchCardOrder）
        // saleType 传 赠送 / 随订单购买 / 顾客自助购买 之一即按该方式过滤，不传或传空 = 全部。
        // 返回里带筛选后全集的张数与销售额合计（不只是当前页）。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardSalesByStaff(string? keyword,
            DateTime? startDate = null, DateTime? endDate = null, string? saleType = null,
            int pageIndex = 1, int pageSize = 20, string sessionKey = "", string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            if (pageIndex < 1) pageIndex = 1;
            if (pageSize < 1 || pageSize > 100) pageSize = 20;
            keyword = string.IsNullOrWhiteSpace(keyword) ? null : Util.UrlDecode(keyword).Trim();

            var q = _db.punchCard.AsQueryable();
            // 日期按开卡/购买时间（create_date）筛，与列表上显示的那个时间同一口径。
            // 有关键字时放宽到全时段：默认区间是「今天」，不放宽的话按手机号找一张老卡永远搜不到
            //（与租赁/养护订单列表「手机/备注搜索放宽到全时段」同一约定）
            if (keyword == null)
            {
                if (startDate != null)
                {
                    q = q.Where(c => c.create_date >= ((DateTime)startDate).Date);
                }
                if (endDate != null)
                {
                    q = q.Where(c => c.create_date < ((DateTime)endDate).Date.AddDays(1));
                }
            }
            if (keyword != null)
            {
                // 关键字匹配 卡名 / 顾客姓名 / 手机号：后两者要先按会员反查，
                // 直接 join member+msa 会让分页计数变复杂，这里先解析成 memberId 集合
                List<int> hitMemberIds = await _db.memberSocialAccount
                    .Where(m => m.valid == 1 && m.type.Trim().Equals("cell") && m.num.Contains(keyword))
                    .Select(m => m.member_id).Distinct().ToListAsync();
                List<int> nameHits = await _db.member
                    .Where(m => m.real_name != null && m.real_name.Contains(keyword))
                    .Select(m => m.id).ToListAsync();
                hitMemberIds.AddRange(nameHits);
                q = q.Where(c => c.card_name.Contains(keyword) || hitMemberIds.Contains(c.member_id));
            }
            // 销售方式要走「卡 → retail → order.type」两跳，PunchCard 上没有导航属性、写不进 SQL 过滤，
            // 只能把关键字/日期收敛后的候选集拉回内存分类。punch_card 数据量很小（一个雪季几百条），
            // 而且分页前必须拿到全集才能算「筛选后共几张、销售额合计多少」，代价可以接受。
            var candidates = await q.Select(c => new { c.id, c.source_retail_id, c.is_refund })
                .AsNoTracking().ToListAsync();
            List<int> candRetailIds = candidates.Where(c => c.source_retail_id != null)
                .Select(c => (int)c.source_retail_id).Distinct().ToList();
            var candRetails = await _db.retail.Where(r => candRetailIds.Contains(r.id))
                .Select(r => new { r.id, r.order_id, r.deal_price }).AsNoTracking().ToListAsync();
            List<int> candOrderIds = candRetails.Where(r => r.order_id != null)
                .Select(r => (int)r.order_id).Distinct().ToList();
            var candOrders = await _db.order.Where(o => candOrderIds.Contains(o.id))
                .Select(o => new { o.id, o.type, o.code }).AsNoTracking().ToListAsync();

            Dictionary<int, string> saleTypeMap = new Dictionary<int, string>();
            Dictionary<int, double?> salePriceMap = new Dictionary<int, double?>();
            Dictionary<int, string> orderCodeMap = new Dictionary<int, string>();
            foreach (var c in candidates)
            {
                var r = c.source_retail_id == null ? null
                    : candRetails.Where(x => x.id == (int)c.source_retail_id).FirstOrDefault();
                var o = (r == null || r.order_id == null) ? null
                    : candOrders.Where(x => x.id == (int)r.order_id).FirstOrDefault();
                saleTypeMap[c.id] = r == null ? "赠送"
                    : (o != null && o.type == "租赁" ? "随订单购买" : "顾客自助购买");
                salePriceMap[c.id] = r == null ? (double?)null : r.deal_price;
                orderCodeMap[c.id] = o == null ? "" : (o.code ?? "");
            }

            saleType = string.IsNullOrWhiteSpace(saleType) ? null : Util.UrlDecode(saleType).Trim();
            var matched = candidates.Where(c => saleType == null || saleTypeMap[c.id] == saleType).ToList();

            // 销售额只累计没退款的：钱已经原路退回去了，计进合计等于虚增。
            // 退款的张数/金额单独给出来，界面上标一句，免得看着"对不上"
            int total = matched.Count;
            double totalAmount = 0;
            int refundCount = 0;
            double refundAmount = 0;
            foreach (var c in matched)
            {
                double price = salePriceMap[c.id] ?? 0;
                if (c.is_refund) { refundCount++; refundAmount += price; }
                else { totalAmount += price; }
            }
            totalAmount = Math.Round(totalAmount, 2);
            refundAmount = Math.Round(refundAmount, 2);

            List<int> pageIds = matched.Select(c => c.id).OrderByDescending(x => x)
                .Skip((pageIndex - 1) * pageSize).Take(pageSize).ToList();
            List<PunchCard> cards = await _db.punchCard.Where(c => pageIds.Contains(c.id))
                .AsNoTracking().ToListAsync();
            cards = cards.OrderByDescending(c => c.id).ToList();

            // 会员姓名/性别/手机号：批量取，避免逐行走 Member.cell 计算属性（那要带出整个 MSA 集合）
            List<int> memberIds = cards.Select(c => c.member_id).Distinct().ToList();
            var members = await _db.member.Where(m => memberIds.Contains(m.id))
                .Select(m => new { m.id, m.real_name, m.gender }).AsNoTracking().ToListAsync();
            var cells = await _db.memberSocialAccount
                .Where(m => memberIds.Contains(m.member_id) && m.valid == 1
                    && m.type.Trim().Equals("cell") && m.num != null && m.num != "")
                .Select(m => new { m.member_id, m.num }).AsNoTracking().ToListAsync();

            // 销售方式 / 售价 / 关联订单号在上面分类那一轮已经解析好，这里直接取
            var items = cards.Select(c =>
            {
                var m = members.Where(x => x.id == c.member_id).FirstOrDefault();
                return new
                {
                    c.id,
                    c.card_name,
                    c.biz_type,
                    c.total,
                    punches = c.punches ?? 0,
                    remaining = c.remaining,             // 季卡为 null
                    isSeason = c.total == null,
                    isRefund = c.is_refund,
                    memberId = c.member_id,
                    memberName = m == null ? "" : (m.real_name ?? ""),
                    memberGender = m == null ? "" : (m.gender ?? ""),
                    memberCell = cells.Where(x => x.member_id == c.member_id)
                        .Select(x => x.num).FirstOrDefault() ?? "",
                    saleType = saleTypeMap[c.id],
                    orderCode = orderCodeMap[c.id],
                    salePrice = salePriceMap[c.id],
                    createDateStr = c.create_date.ToString("yyyy-MM-dd HH:mm")
                };
            }).ToList();

            return Ok(new ApiResult<object>()
            {
                code = 0, message = "",
                data = new { items, total, totalAmount, refundCount, refundAmount, pageIndex, pageSize }
            });
        }

        // 修改季卡绑定的装备类型/品牌/长度（管理后台，staff≥200）。
        // 开卡时是按第一次养护的装备自动绑的，绑错了（类型选错、品牌填错）只能在这里改。
        // 三项**必须要么全填、要么全空**：
        //   全空 = 退回「未开卡」，下次用这张卡养护时按当次装备重新开卡
        //         （口径见 CareController.IsSeasonCardUnbound——它要求三项都空才算未绑定）
        //   缺一项 = 残缺绑定，这张季卡以后再也匹配不上任何装备，等于废掉，所以直接拒绝
        // serial 不作为编辑项（很多装备本来就没序列号，也不参与匹配），但三项清空时一并清掉，
        // 让卡干净地回到未开卡状态。
        [HttpGet("{cardId}")]
        public async Task<ActionResult<ApiResult<object>>> UpdatePunchCardEquipByStaff(int cardId,
            string? equipType, string? brand, string? scale, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            PunchCard card = await _db.punchCard.Where(c => c.id == cardId).FirstOrDefaultAsync();
            if (card == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "卡不存在", data = null });
            }
            if (card.total != null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "只有季卡才绑定装备", data = null });
            }
            string newType = (Util.UrlDecode(equipType ?? "")).Trim();
            string newBrand = (Util.UrlDecode(brand ?? "")).Trim();
            string newScale = (Util.UrlDecode(scale ?? "")).Trim();
            // 装备类型必须是养护业务认的那两种，否则养护开单永远匹配不上这张卡
            if (newType != "" && newType != "双板" && newType != "单板")
            {
                return Ok(new ApiResult<object>() { code = 1, message = "装备类型只能是双板或单板", data = null });
            }
            int filled = (newType == "" ? 0 : 1) + (newBrand == "" ? 0 : 1) + (newScale == "" ? 0 : 1);
            if (filled != 0 && filled != 3)
            {
                return Ok(new ApiResult<object>()
                {
                    code = 1,
                    message = "装备类型、品牌、长度要么全部填写，要么全部留空（留空表示这张卡退回未开卡状态）",
                    data = null
                });
            }
            // 同一个品牌换种写法不算改；换了且认得出的用该品牌现在的名字
            newBrand = (await BrandCatalog.LoadAsync(_db)).Canonical(newType, card.equip_type, card.equip_brand, newBrand) ?? "";
            _db.BrandStaffId = staff.id;
            string prev = (card.equip_type ?? "") + " / " + (card.equip_brand ?? "") + " / " + (card.equip_scale ?? "");
            card.equip_type = newType == "" ? null : newType;
            card.equip_brand = newBrand == "" ? null : newBrand;
            card.equip_scale = newScale == "" ? null : newScale;
            if (filled == 0)
            {
                card.equip_serial = null;   // 三项清空 = 退回未开卡，残留的序列号一并清掉
            }
            card.update_date = DateTime.Now;
            _db.punchCard.Entry(card).State = EntityState.Modified;   // 全局 NoTracking，必须显式
            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("punch_card", "equip",
                card.id, filled == 0 ? "清空季卡绑定装备" : "修改季卡绑定装备", null, staff.id, prev,
                (card.equip_type ?? "") + " / " + (card.equip_brand ?? "") + " / " + (card.equip_scale ?? ""),
                "管理后台卡销售明细页修改"));
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>() { code = 0, message = "", data = new { id = card.id } });
        }

        // 次卡使用明细（店员侧）：会员详情页点某张卡看核销记录，展示口径与顾客侧完全一致。
        // 与顾客侧的差别只有鉴权：这里按 staff 权限放行（能看会员详情就能看他名下卡的核销记录），
        // 不做"卡属于我"的归属校验；同时**不下发 refund** ——「申请退款」是顾客自助入口，
        // 店员替顾客退款要走店员自己的退款流程，不能在这里给按钮。
        [HttpGet]
        public async Task<ActionResult<ApiResult<object>>> GetPunchCardUsagesByStaff(int cardId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 200)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            PunchCard card = await _db.punchCard.Where(c => c.id == cardId)
                .AsNoTracking().FirstOrDefaultAsync();
            if (card == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "次卡不存在", data = null });
            }
            PunchCardUsageView view = await BuildPunchCardUsageView(card);
            // 店员侧额外带顾客信息：管理后台是「按卡找人」，顾客侧不需要（本来就是自己的卡）
            var m = await _db.member.Where(x => x.id == card.member_id)
                .Select(x => new { x.id, x.real_name, x.gender }).AsNoTracking().FirstOrDefaultAsync();
            string cell = await _db.memberSocialAccount
                .Where(x => x.member_id == card.member_id && x.valid == 1
                    && x.type.Trim().Equals("cell") && x.num != null && x.num != "")
                .Select(x => x.num).FirstOrDefaultAsync();
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    view.card,
                    view.usedTotal,
                    view.usages,
                    member = new
                    {
                        id = card.member_id,
                        name = m == null ? "" : (m.real_name ?? ""),
                        gender = m == null ? "" : (m.gender ?? ""),
                        cell = cell ?? ""
                    }
                }
            });
        }

        public class PunchCardRefundEval
        {
            public bool canRefund { get; set; } = false;        // 可顾客自助退款
            public bool contactStaff { get; set; } = false;      // 不能自助、但引导顾客联系店员处理
            public string blockReason { get; set; } = null;      // 不可自助退款的原因（直接展示给顾客的文案）
            public double refundAmount { get; set; } = 0;        // 应退金额 = 这张卡的购买价
            public Models.Order order { get; set; } = null;
            public Retail retail { get; set; } = null;
            public List<OrderPaymentRefund> refunds { get; set; } = null;   // 已按支付记录分摊好的退款腿
        }

        // 共享：判断一张次卡此刻能不能顾客自助退款，要退多少、从哪几笔支付里退。
        // GetMyPunchCardUsages（只读预判，决定详情页显示什么）和 RefundMyPunchCard（真退款）调同一份，
        // 保证"页面上看到的判断"和"点下去之后的判断"永远一致（同 ComputePunchCardSaleCalc 的做法）。
        private async Task<PunchCardRefundEval> EvaluatePunchCardRefund(PunchCard card, int memberId)
        {
            PunchCardRefundEval eval = new PunchCardRefundEval();
            // 含卡订单一律禁退，即使未使用或取消养护后次数已全部返还。
            if (!card.is_refund)
            {
                eval.contactStaff = true;
                eval.blockReason = card.refund_pending ? "退款正在处理中，请稍后查询" : "请联系门店办理整单退款";
                return eval;
            }
            if (card.is_refund)
            {
                eval.blockReason = "这张卡已退款";
                return eval;
            }
            // 「一次未使用过」双重校验：punches 与 punch_card_used 是两个来源，历史数据可能对不上
            // （见 2026-06-26 的回补脚本），任一显示用过就不许退。
            if ((card.punches ?? 0) > 0
                || await _db.punchCardUsed.AnyAsync(u => u.card_id == card.id && u.valid))
            {
                eval.blockReason = "这张卡已经使用过，不支持退款";
                return eval;
            }
            if (card.source_retail_id == null)
            {
                // 没有 source_retail_id 的两类卡：店员手工发放（GrantPunchCard / 注册开卡礼包），
                // 以及 2026-07-22 次卡销售功能上线前的全部存量卡。系统里都没有可退的线上支付记录，
                // 但其中可能有线下收过钱的，不能武断说"是赠送的"，一律引导找店员人工判断。
                eval.contactStaff = true;
                eval.blockReason = "这张卡没有关联的线上支付记录，不支持自助退款；如需退款请联系店员";
                return eval;
            }
            Retail retail = await _db.retail.Where(r => r.id == card.source_retail_id.Value && r.valid == 1)
                .AsNoTracking().FirstOrDefaultAsync();
            if (retail == null || retail.order_id == null)
            {
                eval.contactStaff = true;
                eval.blockReason = "没有找到这张卡的购买记录，请联系店员";
                return eval;
            }
            eval.retail = retail;
            eval.refundAmount = Math.Round(retail.deal_price, 2);
            if (eval.refundAmount <= 0)
            {
                eval.blockReason = "这张卡的购买金额为 0，无需退款";
                return eval;
            }
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderH.GetOrder(retail.order_id.Value);
            if (order == null)
            {
                eval.contactStaff = true;
                eval.blockReason = "没有找到这张卡的购买订单，请联系店员";
                return eval;
            }
            eval.order = order;
            // 退多少：这张卡的购买价，从订单当前可退余额里按支付记录顺序分摊。
            // 店员在退押金时卖卡的场景，卡钱本质是"少退给顾客的押金"，退卡就等于把这笔押金补退回去，
            // 与顾客自助买卡（纯零售单原路退）是同一个口径，不需要按购买路径分叉。
            List<OrderPaymentRefund> refunds = _orderH.AllocateRefundAcrossPayments(order, eval.refundAmount, "退次卡");
            if (refunds == null || refunds.Count == 0)
            {
                eval.contactStaff = true;
                eval.blockReason = "这笔订单当前可退金额不足，请联系店员";
                return eval;
            }
            // 顾客自助只做微信/支付宝原路退款，现金/挂账等一律转人工。
            // （储值支付已被 AllocateRefundAcrossPayments 排除在外，凑不满金额会在上一步被拦掉）
            for (int i = 0; i < refunds.Count; i++)
            {
                OrderPayment p = order.availablePayments.Where(x => x.id == refunds[i].payment_id).FirstOrDefault();
                string payMethod = (p == null || p.pay_method == null) ? "" : p.pay_method.Trim();
                if (payMethod != "微信支付" && payMethod != "支付宝")
                {
                    eval.contactStaff = true;
                    eval.blockReason = "这张卡不是微信或支付宝支付的，请联系店员办理退款";
                    return eval;
                }
                refunds[i].oper_member_id = memberId;   // 顾客自助没有经手店员，发起人记在会员维度
            }
            eval.refunds = refunds;
            eval.canRefund = true;
            return eval;
        }

        // 我的次卡·自助退款：一次都没核销过的卡，顾客可以自己在详情页申请退款，服务端直接调
        // 微信/支付宝退款接口原路退回。退成功后置 punch_card.is_refund=1，该卡在所有核销入口一律不可用。
        // ⚠️ 严格顺序：先把钱退成功、再置标志位。反过来会出现"卡废了但钱没退"。
        [HttpPost("{cardId}")]
        public async Task<ActionResult<ApiResult<object>>> RefundMyPunchCard(int cardId, string sessionKey,
            string sessionType = "wechat_mini_openid")
        {
            sessionKey = Util.UrlDecode(sessionKey);
            Member member = await _memberHelper.GetMemberBySessionKey(sessionKey, sessionType);
            if (member == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "未找到会员", data = null });
            }
            // 归属校验：cardId 是前端传的，不校验就能退别人的卡
            PunchCard card = await _db.punchCard.Where(c => c.id == cardId && c.member_id == member.id)
                .FirstOrDefaultAsync();
            if (card == null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "次卡不存在", data = null });
            }
            // 幂等：已退过的卡再点（连击/网络重试）直接返回成功，不重复调退款
            if (card.is_refund)
            {
                return Ok(new ApiResult<object>()
                {
                    code = 0, message = "", data = new { refunded = true, refundAmount = 0.0 }
                });
            }
            PunchCardRefundEval eval = await EvaluatePunchCardRefund(card, member.id);
            if (!eval.canRefund)
            {
                return Ok(new ApiResult<object>()
                {
                    code = 1, message = eval.blockReason ?? "这张卡当前不支持退款", data = null
                });
            }
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            // staff 传 null：顾客自助没有经手店员，payment_refund.staff_id 留空、发起人记在 oper_member_id
            ApiResult<Models.Order?> refundResult = await _orderH.RefundCore(eval.order, null, eval.refunds);
            if (refundResult.code != 0)
            {
                return Ok(new ApiResult<object>() { code = 1, message = refundResult.message, data = null });
            }
            // 钱已经退成功：置标志位 + 在销售记录 memo 上留退款痕迹（retail 行保留 valid=1，
            // 让订单里这笔"卖出又退回"的销售不至于凭空消失）
            card.is_refund = true;
            card.update_date = DateTime.Now;
            _db.punchCard.Entry(card).State = EntityState.Modified;   // 全局 NoTracking，必须显式
            Retail retailRow = await _db.retail.Where(r => r.id == card.source_retail_id.Value).FirstOrDefaultAsync();
            if (retailRow != null)
            {
                string refundMemo = $"顾客自助退款 ¥{eval.refundAmount:0.00}（{DateTime.Now:yyyy-MM-dd HH:mm}）";
                retailRow.memo = string.IsNullOrEmpty(retailRow.memo) ? refundMemo : (retailRow.memo + "；" + refundMemo);
                retailRow.update_date = DateTime.Now;
                _db.retail.Entry(retailRow).State = EntityState.Modified;
            }
            string orderLabel = string.IsNullOrEmpty(eval.order.code) ? ("#" + eval.order.id) : eval.order.code;
            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("punch_card", "is_refund", card.id,
                "次卡自助退款", member.id, null, "0", "1",
                $"退款 ¥{eval.refundAmount:0.00}，订单 {orderLabel}"));
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { refunded = true, refundAmount = eval.refundAmount }
            });
        }

        public class PunchCardSaleCalc
        {
            public Models.Order order { get; set; }
            public Product product { get; set; }
            public SkiRentPunchQueueResult skiQueue { get; set; }
            public int punchCountNow { get; set; }
            public double freedRentValue { get; set; }
            public double refundableDepositBeforeCard { get; set; }
            public double totalBenefit { get; set; }
            public double priceDiff { get; set; }
            public string errorMessage { get; set; } = null;   // 非 null 代表试算失败，不应继续往下走
        }

        // 共享：购买次卡的核心试算逻辑。每次调用都重新从数据库现算，不接受/信任任何客户端传来的价格或次数——
        // PreparePunchCardSale（只读预览）、StartPunchCardSaleQr、FinalizePunchCardSale 都调这一份，
        // 保证"预览看到的数字"和"最终结算用的数字"永远是同一套计算口径。
        private async Task<PunchCardSaleCalc> ComputePunchCardSaleCalc(int orderId, int productId)
        {
            PunchCardSaleCalc calc = new PunchCardSaleCalc();
            if (await _db.rentalBenefitSettlement.AnyAsync(s => s.order_id == orderId))
            {
                calc.errorMessage = "本单优惠已核销，不能再购买次卡抵扣";
                return calc;
            }
            if (await _db.rentalBenefitPreference.AnyAsync(p => p.order_id == orderId && p.mode == "auto"))
            {
                calc.errorMessage = "请先关闭自动匹配，再选择购买次卡";
                return calc;
            }
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderH.GetOrder(orderId);
            if (order == null || order.member_id == null)
            {
                calc.errorMessage = "未找到订单/会员";
                return calc;
            }
            calc.order = order;
            string calcCatCode = await ResolveNextCardCategoryCode("租赁");
            Product product = string.IsNullOrEmpty(calcCatCode) ? null : await _db.product.Where(p => p.id == productId && p.category_code == calcCatCode
                && p.valid == 1 && p.on_shelves == 1 && p.punch_total != null).AsNoTracking().FirstOrDefaultAsync();
            if (product == null)
            {
                calc.errorMessage = "商品不存在或已下架";
                return calc;
            }
            calc.product = product;
            SkiRentPunchQueueResult q = await BuildSkiRentPunchQueue(orderId);
            calc.skiQueue = q;
            int totalPunchNeed = 0;
            foreach (Models.Rental r in q.skiRentals)
            {
                int days = q.queue.Where(d => d.rental_id == r.id).Select(d => d.rental_date.Date).Distinct().Count();
                totalPunchNeed += days;
            }
            List<PunchCardUsed> usedList = await _db.punchCardUsed
                .Where(u => u.order_id == orderId && u.valid).AsNoTracking().ToListAsync();
            int usedPunches = 0;
            for (int i = 0; i < usedList.Count; i++) usedPunches += usedList[i].punch_count;
            int punchCountNow = totalPunchNeed - usedPunches;
            if (punchCountNow < 0) punchCountNow = 0;
            calc.punchCountNow = punchCountNow;
            if (punchCountNow > product.punch_total.Value)
            {
                calc.errorMessage = "本单应核销次数超过次卡总次数，无法购买";
                return calc;
            }
            var netRent = await PunchNetRentAsync(q.queue);
            calc.freedRentValue = Math.Round(q.queue.Take(punchCountNow).Sum(d => netRent[d.id]), 2);
            // 核销前应退押金：照抄前端已验证的公式（不信任 order.totalRentNeedToRefundAmount，
            // 该 getter 在 GetOrder 路径下因 guarantys 未 Include 恒为 0）
            calc.refundableDepositBeforeCard = Math.Round(Math.Min(order.totalGuarantyAmount ?? 0, order.paidAmount)
                - (order.totalRentSummaryAmount ?? 0) + order.depositPaidAmount, 2);
            calc.totalBenefit = Math.Round(calc.refundableDepositBeforeCard + calc.freedRentValue, 2);
            // 浮点数直接相减会有精度误差（如 0.03-0.02 显示成 0.00999999999999998），四舍五入到分
            calc.priceDiff = Math.Round(product.sale_price - calc.totalBenefit, 2);
            return calc;
        }

        // 购买次卡·试算（只读，不写库）：算出本单应核销次数、这些次数立即免除的租金金额、核销前的应退押金，
        // 与次卡价格比较得出多退/需补的差额。供退押金卖卡弹窗第二步展示；服务端权威计算，前端不得自行拼数字。
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> PreparePunchCardSale(int orderId, int productId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            PunchCardSaleCalc calc = await ComputePunchCardSaleCalc(orderId, productId);
            if (calc.errorMessage != null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = calc.errorMessage, data = null });
            }
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new
                {
                    productId = calc.product.id,
                    cardName = calc.product.name,
                    price = calc.product.sale_price,
                    punchTotal = calc.product.punch_total,
                    punchCountNow = calc.punchCountNow,
                    freedRentValue = calc.freedRentValue,
                    refundableDepositBeforeCard = calc.refundableDepositBeforeCard,
                    totalBenefit = calc.totalBenefit,
                    priceDiff = calc.priceDiff
                }
            });
        }

        public class StartPunchCardSaleQrRequest
        {
            public int productId { get; set; }
        }

        // 购买次卡·发起补差价（仅"扫码"结算方式需要，因为它是唯一真正跨请求异步的场景）：
        // 创建一个 valid=0 的 pending 零售行，代表"一次购买尝试已发起、钱还没到"。返回 priceDiff
        // 供前端接着调现成的 Order/GetWepayPayment 或 Order/GetAlipayMiniPayment（amount=priceDiff）
        // 生成二维码——不在这里内部调用那两个接口（它们是另一个 controller 上的 HTTP action，
        // 直接方法调用要拆它们的 ActionResult 包装类型，不如让前端走既有 HTTP 调用路径干净）。
        // 如果顾客后续一直不扫码，这个 pending 行和随之产生的待支付单就永远停留在无效/待支付状态，
        // 无需清理，订单其余状态（rentals/rental_detail/押金）完全不受影响。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<object>>> StartPunchCardSaleQr(int orderId,
            [FromBody] StartPunchCardSaleQrRequest req, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "没有权限", data = null });
            }
            PunchCardSaleCalc calc = await ComputePunchCardSaleCalc(orderId, req.productId);
            if (calc.errorMessage != null)
            {
                return Ok(new ApiResult<object>() { code = 1, message = calc.errorMessage, data = null });
            }
            if (calc.priceDiff <= 0)
            {
                return Ok(new ApiResult<object>() { code = 1, message = "本次购买无需补差价，请使用多退结算方式", data = null });
            }
            Retail retail = new Retail()
            {
                order_id = orderId,
                product_id = req.productId,
                deal_price = calc.product.sale_price,
                sale_price = calc.product.sale_price,
                order_type = "租赁附加",
                retail_type = "租赁卡类",
                valid = 0,
                memo = "购买次卡待补差价"
            };
            await _db.retail.AddAsync(retail);
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<object>()
            {
                code = 0,
                message = "",
                data = new { retailId = retail.id, priceDiff = calc.priceDiff }
            });
        }

        public class FinalizePunchCardSaleSettlement
        {
            public string method { get; set; }          // "refund" | "cash" | "deposit" | "qr"
            public int? retailId { get; set; }          // qr 方式：StartPunchCardSaleQr 建的 pending retail id
            public int? qrPaymentId { get; set; }       // qr 方式：顾客已扫码支付成功的 OrderPayment id
            public string payMethodLabel { get; set; }  // cash 方式：具体收款方式文案，如"现金"
        }

        public class FinalizePunchCardSaleRequest
        {
            public int productId { get; set; }
            public FinalizePunchCardSaleSettlement settlement { get; set; }
        }

        // 购买次卡·确认落地：服务端重新算一遍数字（绝不信任客户端传来的价格/差额），把结算腿的钱
        // 落地之后，才创建/翻有效 retail + 建 PunchCard + 核销本单次数，全部在同一个 SaveChangesAsync
        // 事务里完成。任何一步失败都不会出现"钱扣了但卡没建"或"卡建了但钱没结算"的半成品状态——
        // 钱没落地之前，什么都不写；money 之后才写 retail(valid=1)/PunchCard/PunchCardUsed。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order?>>> FinalizePunchCardSale(int orderId,
            [FromBody] FinalizePunchCardSaleRequest req, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "没有权限", data = null });
            }
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            // 幂等守卫：这单这个商品已经成功卖过（valid=1），直接返回既有结果，不重复处理
            bool already = await _db.retail.AnyAsync(r => r.order_id == orderId && r.product_id == req.productId && r.valid == 1);
            if (already)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 0, message = "", data = await _orderH.GetOrder(orderId) });
            }
            PunchCardSaleCalc calc = await ComputePunchCardSaleCalc(orderId, req.productId);
            if (calc.errorMessage != null)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = calc.errorMessage, data = null });
            }
            Models.Order order = calc.order;
            string method = (req.settlement?.method ?? "").Trim();

            // 身份核验门槛：wechat_unverified==true（含此前已核验过 / qr 结算腿刚好是顾客本人付款——
            // 后者由 DealSuccessPaidOrder 在微信/支付宝支付成功回调里自动同步，这里重新读到的就是最新值）
            // 才放行；否则一律拒绝，要求先完成核验（复用"次卡消费"/"储值付租金"同一套扫码核验入口）。
            if (!order.wechat_unverified)
            {
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "请先完成微信身份核验", data = null });
            }

            Retail retail = null;
            if (method == "qr")
            {
                if (req.settlement.retailId == null || req.settlement.qrPaymentId == null)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "缺少扫码支付信息", data = null });
                }
                retail = await _db.retail.Where(r => r.id == req.settlement.retailId.Value && r.order_id == orderId
                    && r.product_id == req.productId && r.valid == 0).FirstOrDefaultAsync();
                if (retail == null)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未找到待结算的购卡记录", data = null });
                }
                // 不信任客户端"已支付"的说法，自己重新查一遍支付表
                OrderPayment qrPayment = await _db.orderPayment.Where(p => p.id == req.settlement.qrPaymentId.Value
                    && p.order_id == orderId).AsNoTracking().FirstOrDefaultAsync();
                if (qrPayment == null || qrPayment.status != "支付成功"
                    || Math.Round(qrPayment.amount, 2) != Math.Round(calc.priceDiff, 2))
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "支付尚未完成", data = null });
                }
            }
            else if (method == "refund")
            {
                if (calc.priceDiff > 0)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "需要补差价，不能走退款方式结算", data = null });
                }
                double refundAmt = Math.Round(-calc.priceDiff, 2);
                if (refundAmt > 0)
                {
                    List<OrderPaymentRefund> refunds = _orderH.AllocateRefundAcrossPayments(order, refundAmt, "购买次卡多退");
                    if (refunds == null)
                    {
                        return Ok(new ApiResult<Models.Order?>() { code = 1, message = "可退金额不足，无法自动分摊退款", data = null });
                    }
                    if (refunds.Count > 0)
                    {
                        ApiResult<Models.Order?> refundResult = await _orderH.RefundCore(order, staff, refunds);
                        if (refundResult.code != 0)
                        {
                            return Ok(new ApiResult<Models.Order?>() { code = 1, message = refundResult.message, data = null });
                        }
                        order = refundResult.data;
                    }
                }
            }
            else if (method == "cash")
            {
                if (calc.priceDiff <= 0)
                {
                    return Ok(new ApiResult<Models.Order?>() { code = 1, message = "本次无需补差价", data = null });
                }
                OrderPayment cashPayment = new OrderPayment()
                {
                    id = 0,
                    order_id = orderId,
                    pay_method = string.IsNullOrWhiteSpace(req.settlement.payMethodLabel) ? "现金" : req.settlement.payMethodLabel,
                    staff_id = staff.id,
                    member_id = order.member_id,
                    amount = calc.priceDiff,
                    status = "支付成功",
                    paid_date = DateTime.Now,
                    create_date = DateTime.Now
                };
                await _db.orderPayment.AddAsync(cashPayment);
                await _db.SaveChangesAsync();
            }
            else
            {
                // 购买次卡不支持储值扣款结算（不信任客户端传来的 method，服务端明确拒绝）
                return Ok(new ApiResult<Models.Order?>() { code = 1, message = "未知的结算方式", data = null });
            }

            // 钱已经落地：建/翻有效 retail → 建 PunchCard → 核销本单次数 → 互相回填。
            // memo 里把「买了什么卡、本单核销几次、结算方式与金额」写清楚，作为这笔销售自带的可读记录——
            // 订单详情页展示"次卡销售"时直接读这段 memo，不需要另外回溯支付/退款记录去拼凑结算细节。
            string settlementDesc;
            if (method == "qr")
            {
                settlementDesc = $"扫码支付补差价 ¥{Math.Round(calc.priceDiff, 2):0.00}";
            }
            else if (method == "cash")
            {
                string label = string.IsNullOrWhiteSpace(req.settlement.payMethodLabel) ? "现金" : req.settlement.payMethodLabel;
                settlementDesc = $"{label}补差价 ¥{Math.Round(calc.priceDiff, 2):0.00}";
            }
            else
            {
                double refundAmt = Math.Round(-calc.priceDiff, 2);
                settlementDesc = refundAmt > 0 ? $"多退 ¥{refundAmt:0.00}（已退款）" : "价格与应退押金及免租金额相抵，无需补退";
            }
            string saleMemo = $"购买『{calc.product.name}』次卡（共{calc.product.punch_total}次，¥{calc.product.sale_price:0.00}）；本单核销{calc.punchCountNow}次；{settlementDesc}";
            // 挂了这笔零售子订单后，本单变成"复合型订单"（子订单跨了 租赁/零售 两种业务类型）——
            // order.is_package 就是为这个概念设计的字段，一直没人写过；这里补上。用轻量单独查询
            // （不带任何导航），避免对 calc.order 这种已加载了 member/rentals 等一堆导航属性的
            // 完整对象做 Entry().State=Modified 时可能触发的 TrackGraph 附加问题（同 VerifyWechatIdentity 写法）。
            Models.Order orderRow = await _db.order.Where(o => o.id == orderId).FirstOrDefaultAsync();
            if (orderRow != null && orderRow.is_package != 1)
            {
                orderRow.is_package = 1;
                _db.order.Entry(orderRow).State = EntityState.Modified;
            }
            if (method == "qr")
            {
                retail.valid = 1;
                retail.memo = saleMemo;
                retail.update_date = DateTime.Now;
                _db.retail.Entry(retail).State = EntityState.Modified;
            }
            else
            {
                retail = new Retail()
                {
                    order_id = orderId,
                    product_id = req.productId,
                    deal_price = calc.product.sale_price,
                    sale_price = calc.product.sale_price,
                    order_type = "租赁附加",
                    retail_type = "租赁卡类",
                    valid = 1,
                    memo = saleMemo
                };
                await _db.retail.AddAsync(retail);
            }
            PunchCard card = new PunchCard()
            {
                biz_type = "租赁",
                card_name = calc.product.name,
                member_id = (int)order.member_id,
                total = calc.product.punch_total,
                // 初始已用次数必须从 0 开始；本单需要核销的次数由 WriteOffSkiPunches 统一累加。
                // 之前这里先写 calc.punchCountNow，后面又 WriteOff 一次，导致「剩余次数」被双扣。
                punches = 0,
                create_date = DateTime.Now
            };
            await _db.punchCard.AddAsync(card);
            await _db.SaveChangesAsync();   // 先落 retail.id / card.id，供下面互相回填引用

            if (calc.punchCountNow > 0)
            {
                await WriteOffSkiPunches(card, calc.skiQueue.queue, calc.punchCountNow, orderId, staff.id);
            }
            card.source_retail_id = retail.id;
            _db.punchCard.Entry(card).State = EntityState.Modified;
            retail.punch_card_id = card.id;
            _db.retail.Entry(retail).State = EntityState.Modified;
            await _db.SaveChangesAsync();

            Models.Order updated = await _orderH.GetOrder(orderId);
            return Ok(new ApiResult<Models.Order?>() { code = 0, message = "", data = updated });
        }

        [HttpGet]
        public async Task ContinueRentOrder(DateTime? rentDate = null)
        {
            if (rentDate == null)
            {
                rentDate = DateTime.Now.Date.AddDays(1).Date;
            }
            List<Models.Order> orders = await _db.order
                .Include(o => o.rentals).ThenInclude(r => r.rentItems).ThenInclude(i => i.logs)
                .Include(o => o.rentals).ThenInclude(r => r.details).ThenInclude(d => d.rentPrice)
                .Include(o => o.rentals).ThenInclude(r => r.pricePresets)
                // 订单了结关闭（closed = 1）就不再续租（2026-11-03 用户定）：以前只看租赁有没有归还，
                // 关单了装备却一直没还的旧单每晚还会继续加明细行
                .Where(o => o.valid == 1 && o.closed == 0 && o.type == "租赁"
                    && o.rentals.Any(r => r.valid == 1 && r.settled == 0
                    && r.rentItems != null && r.rentItems.Count > 0
                    //&& o.id == 67390
                    //&& r.rentItems.Where(i => i.status != "已归还").ToList().Count > 0
                ))
                .AsNoTracking().ToListAsync();
            for (int i = 0; i < orders.Count; i++)
            {
                if (((DateTime)rentDate).Date < orders[i].biz_date.Date)
                {
                    continue;
                }
                for (int j = 0; orders[i].rentals != null && j < orders[i].rentals.Count; j++)
                {
                    Rental rental = orders[i].rentals[j];
                    rental.order = orders[i];
                    await ContinueRental(rental, (DateTime)rentDate);
                }
            }
        }
        [NonAction]
        public async Task ContinueRental(Models.Rental rental, DateTime rentDate)
        {
            await RentalChargeLock.WaitAsync();
            try
            {
                if (!ContinueRentRules.UsesMultiDayFromFirstDay(await ShopNameOfRentalAsync(rental)))
                {
                    await ContinueRentalCore(rental, rentDate);
                    return;
                }
                await using var tx = _db.Database.CurrentTransaction == null
                    ? await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable) : null;
                await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:rental-charge:" + rental.id);
                // 续租入口先读了订单快照；拿锁后重新读取，不能为已归还或关单的订单生成次日租金。
                var current = await GetRental(rental.id);
                if (current?.order != null && current.order.valid == 1 && current.order.closed == 0)
                    await ContinueRentalCore(current, rentDate);
                if (tx != null) await tx.CommitAsync();
            }
            finally { RentalChargeLock.Release(); }
        }

        private async Task ContinueRentalCore(Models.Rental rental, DateTime rentDate)
        {
            if (rental.settled == 1 || rental.valid == 0
                || (rental.start_date != null && rentDate.Date < rental.start_date.Value.Date)
                || !AllRequiredItemsIssued(rental))
            {
                return;
            }

            // 生效或最后发放时若因价目缺失没能建首日租金，续租前先补首日。
            // 已作废的历史租金也算曾经计租，避免把人工免除的旧明细重新建出来。
            bool everCharged = await _db.rentalDetail.AsNoTracking()
                .AnyAsync(d => d.rental_id == rental.id && d.charge_type == "租金");
            if (!everCharged)
            {
                DateTime completedAt = rental.rentItems.Where(i => i.valid == 1 && !i.noNeed && i.status != "已更换")
                    .Max(i => i.pickDate!.Value);
                DateTime firstDate = rental.start_date != null && rental.start_date.Value > completedAt
                    ? rental.start_date.Value.Date : completedAt.Date;
                if (firstDate > rentDate.Date) return;
                await SetRentalDetailCore(rental.id, firstDate, rental.staff_id);
                if (!await _db.rentalDetail.AsNoTracking().AnyAsync(d => d.rental_id == rental.id
                    && d.valid == 1 && d.charge_type == "租金")) return;
            }

            List<Models.RentalDetail> details = await _db.rentalDetail
                .Where(d => d.valid == 1 && d.charge_type == "租金" && d.rental_date.Date == rentDate.Date && d.rental_id == rental.id)
                .AsNoTracking().ToListAsync();
            if (details.Count > 0)
            {
                return;
            }
            // 只有「生效」的 rental 才按天计费：至少一件装备当前真在外（已发放/暂存）。
            // 旧条件 i.status != "已归还" 会把「未发放」「已更换」也算成在租 → 从没发出去的装备也天天计租金（虚账根因）。
            // status 由 RentItemLog 派生（无领还事件=「未发放」），外层 ContinueRentOrder 已 Include rentItems.logs。
            if (rental.settled == 1 || rental.valid == 0
            || rental.rentItems.Where(i => i.status == "已发放" || i.status == "暂存" || i.status == "已暂存").Count() == 0
            || rental.details.Where(d => d.valid == 1 && d.charge_type == "租金" && d.rental_date.Date == rentDate.Date).Count() > 0)
            {
                return;
            }
            // 崇礼旗舰店（2026-11-22 用户定）：续租时每天的价格都按多日价，第一天也改。到这里说明下面就要生成这一天的续租行了，
            // 第一次续租的订单在这一刻把第一天改成多日价（之后每天本来就是多日价）；已经续租过的订单不再动已记的行。
            if (ContinueRentRules.UsesMultiDayFromFirstDay(await ShopNameOfRentalAsync(rental)))
            {
                await RepriceFirstDayAtMultiDayPriceAsync(rental, rentDate);
            }
            string? rentType = null;
            string? scene = "门市";
            string? dayType = rentDate.DayOfWeek == DayOfWeek.Saturday || rentDate.DayOfWeek == DayOfWeek.Sunday ? "周末" : "平日";
            double? discountAmount = null;
            RentalPricePreset preset = rental.pricePresets
                .Where(p => p.rent_date.Date == rentDate.Date).FirstOrDefault();
            if (preset != null)
            {
                rentType = preset.rent_type;
                scene = preset.scene;
                dayType = preset.day_type;
                discountAmount = preset.discount == 0 ? null : preset.discount;
            }
            else
            {
                rentType = "多日";
                // 没有当天的价格预设：沿用上一天租金的场景（开单选了预约价，之后每天都按预约价续）。
                // 只沿用「预约」：其它（门市、历史上的 会员 / 脏值）仍和以前一样按门市取价，不改历史行为。
                Models.RentalDetail? prevRent = rental.details
                    .Where(d => d.valid == 1 && d.charge_type == "租金" && d.rental_date.Date < rentDate.Date)
                    .OrderByDescending(d => d.rental_date).ThenByDescending(d => d.id).FirstOrDefault();
                if (RentSceneRules.IsReserve(prevRent?.scene))
                {
                    scene = RentSceneRules.Reserve;
                }
                else if (prevRent?.memo == ContinueRentRules.FlagshipSingleDayMemo
                    && RentSceneRules.IsReserve(rental.pricePresets.FirstOrDefault(p => p.rent_date.Date == prevRent.rental_date.Date)?.scene))
                {
                    scene = RentSceneRules.Reserve;
                }
            }
            RentPrice? price = await FindCatalogPriceAsync(rental, dayType, rentType, scene);
            // 预约价目表里查不到这天的价（预约价只配了一部分商品/场次）：退回门市价，别记成 0 元租金；这天的场景也记门市
            if (price == null && preset == null && RentSceneRules.IsReserve(scene))
            {
                scene = RentSceneRules.Shop;
                price = await FindCatalogPriceAsync(rental, dayType, rentType, scene);
            }
            double newPrice = (double)(price == null ? 0 : price.price);
            if (preset != null)
            {
                newPrice = preset.price;
            }
            else
            {
                RentalPricePreset manualPreset = rental.pricePresets
                    .Where(p => p.manual).FirstOrDefault();
                if (manualPreset != null)
                {
                    newPrice = manualPreset.price;
                }
            }
            // 连租按预约价封顶（2026-11-09 用户定）：连租时每天的租金超过预约价都按预约价算——
            // 下一日大于预约价就记预约价，上一日已记的租金大于预约价的也改成预约价（和下一日租金同一次 SaveChanges 落库）。
            // 预约价 = 价目表里同门店、同品类（或套餐）、同场次、同日类型、scene = 预约 的那档价；查不到就不封顶。
            // 店员手改过价（preset.manual）的租赁以店员为准，不封顶。
            if (!rental.pricePresets.Any(p => p.manual) && !string.IsNullOrWhiteSpace(dayType) && !string.IsNullOrWhiteSpace(rentType))
            {
                RentPrice? reservePrice = await FindCatalogPriceAsync(rental, dayType.Trim(), rentType.Trim(), "预约");
                if (reservePrice?.price != null && newPrice > reservePrice.price.Value)
                {
                    newPrice = reservePrice.price.Value;
                    price = reservePrice;
                    scene = RentSceneRules.Reserve;   // 封顶后用的就是预约价，这天记预约
                }
                await CapPreviousDayRentAtReservePriceAsync(rental, rentDate);
            }
            // 学员卡：沿用租赁开单时选的卡（rental.coach_card_id），按当天日租金折扣；店员手改过价的租赁不套
            CoachCard? coachCard = null;
            double coachDiscount = 0;
            if (!rental.pricePresets.Any(p => p.manual))
            {
                (coachCard, coachDiscount) = await CoachRentalDiscountAsync(rental, rentDate, newPrice);
                if (coachCard != null && coachDiscount > (discountAmount ?? 0))
                {
                    discountAmount = coachDiscount;
                }
                else
                {
                    coachCard = null;
                }
            }
            Models.RentalDetail detail = new Models.RentalDetail()
            {
                id = 0,
                rental_id = rental.id,
                rent_price_id = price == null ? null : price.id,
                scene = RentSceneRules.Normalize(scene),   // 这天租金是门市价还是预约价
                charge_type = "租金",
                rental_date = rentDate,
                rent_item_id = null,
                amount = newPrice,
                memo = "系统续租",
                staff_id = rental.staff_id,
                valid = 1,
                create_date = DateTime.Now
            };
            await _db.rentalDetail.AddAsync(detail);
            await _db.SaveChangesAsync();
            if (discountAmount != null && discountAmount > 0)
            {
                Discount discountObj = new Discount()
                {
                    id = 0,
                    amount = (double)discountAmount,
                    order_id = rental.order_id,
                    biz_type = "租赁",
                    biz_id = rental.id,
                    sub_biz_type = "日租金",
                    sub_biz_id = detail.id,
                    staff_id = rental.staff_id,
                    member_id = null,
                    valid = 1,
                    create_date = DateTime.Now

                };

                await _db.discount.AddAsync(discountObj);
                await _db.SaveChangesAsync();
            }
            if (coachCard != null)
            {
                await new CoachPricingService(_db).RecordUseAsync(coachCard, rental.order_id, "租赁", rental.id, detail.id,
                    CoachCardRules.ModeRate, coachCard.rental_rate_snapshot ?? 0, newPrice, coachDiscount, DateTime.Now);
            }
        }
        private async Task<string?> ShopNameOfRentalAsync(Models.Rental rental)
        {
            string? shop = rental.order?.shop;
            if (!string.IsNullOrWhiteSpace(shop))
            {
                return shop;
            }
            return await _db.order.AsNoTracking().Where(o => o.id == rental.order_id).Select(o => o.shop).FirstOrDefaultAsync();
        }
        // 崇礼旗舰店续租：第一次续租时把第一天的租金改成多日价（见 ContinueRentRules）。
        // 「第一次续租」= 这天之前只有一条有效租金行，而且它不是系统续租生成的；已经续租过的订单（有两条以上，或剩下的唯一一条是续租行）不动。
        // 多日价按第一天自己的日类型、场景查（预约价租赁查预约的多日价，查不到退回门市价）；只往低改，多日价不比第一天低就不动。
        // 手改过价（preset.manual）的租赁以店员为准。改动写审计日志，由调用方随这一天的租金一起 SaveChanges。
        private async Task RepriceFirstDayAtMultiDayPriceAsync(Models.Rental rental, DateTime rentDate)
        {
            if (rental.pricePresets.Any(p => p.manual))
            {
                return;
            }
            List<Models.RentalDetail> prior = await _db.rentalDetail.AsTracking()
                .Where(d => d.rental_id == rental.id && d.valid == 1 && d.charge_type == "租金" && d.rental_date.Date < rentDate.Date)
                .ToListAsync();
            if (prior.Count != 1 || (prior[0].memo ?? "").Trim() == ContinueRentRules.SystemContinueMemo)
            {
                return;
            }
            Models.RentalDetail first = prior[0];
            string? dayType = null;
            if (first.rent_price_id != null)
            {
                dayType = (await _db.rentPrice.AsNoTracking().FirstOrDefaultAsync(p => p.id == first.rent_price_id))?.day_type;
            }
            if (string.IsNullOrWhiteSpace(dayType))
            {
                dayType = rental.pricePresets.FirstOrDefault(p => p.rent_date.Date == first.rental_date.Date)?.day_type;
            }
            if (string.IsNullOrWhiteSpace(dayType))
            {
                dayType = first.rental_date.DayOfWeek == DayOfWeek.Saturday || first.rental_date.DayOfWeek == DayOfWeek.Sunday ? "周末" : "平日";
            }
            string scene = RentSceneRules.Normalize(first.scene);
            if (first.memo == ContinueRentRules.FlagshipSingleDayMemo)
            {
                var selected = rental.pricePresets.FirstOrDefault(p => p.rent_date.Date == first.rental_date.Date);
                if (selected != null) scene = RentSceneRules.Normalize(selected.scene);
            }
            RentPrice? multi = await FindCatalogPriceAsync(rental, dayType.Trim(), "多日", scene);
            if (multi?.price == null && scene != RentSceneRules.Shop)
            {
                scene = RentSceneRules.Shop;
                multi = await FindCatalogPriceAsync(rental, dayType.Trim(), "多日", scene);
            }
            if (multi?.price == null || multi.price.Value >= first.amount)
            {
                return;
            }
            if (!await RepriceFlagshipContinuationDiscountAsync(rental, first, multi.price.Value)) return;
            double oldAmount = first.amount;
            first.amount = multi.price.Value;
            first.rent_price_id = multi.id;
            first.scene = scene;
            first.update_date = DateTime.Now;
            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("RentDetail", "amount", first.id, ContinueRentRules.SystemContinueMemo,
                null, null, oldAmount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                first.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "崇礼旗舰店续租：第一天（" + first.rental_date.ToString("MM-dd") + "）的租金改按多日价"));
        }
        // 连租按预约价封顶的「上一日」部分：上一日有效的租金明细若大于它那一天场次/日类型对应的预约价，就改成预约价。
        // 旗舰店同时核对并重算学员卡减免；不能安全重算时保留原价并记录待核对。改动随次日租金一起保存。
        private async Task CapPreviousDayRentAtReservePriceAsync(Models.Rental rental, DateTime rentDate)
        {
            DateTime prevDate = rentDate.Date.AddDays(-1);
            Models.RentalDetail? prev = await _db.rentalDetail.AsTracking()
                .Where(d => d.rental_id == rental.id && d.valid == 1 && d.charge_type == "租金" && d.rental_date.Date == prevDate)
                .OrderByDescending(d => d.id).FirstOrDefaultAsync();
            if (prev == null)
            {
                return;
            }
            string? prevRentType = null;
            string? prevDayType = null;
            if (prev.rent_price_id != null)
            {
                RentPrice? used = await _db.rentPrice.AsNoTracking().FirstOrDefaultAsync(p => p.id == prev.rent_price_id);
                prevRentType = used?.rent_type;
                prevDayType = used?.day_type;
            }
            if (string.IsNullOrWhiteSpace(prevRentType) || string.IsNullOrWhiteSpace(prevDayType))
            {
                RentalPricePreset? prevPreset = rental.pricePresets.FirstOrDefault(p => p.rent_date.Date == prevDate);
                prevRentType = prevPreset?.rent_type;
                prevDayType = prevPreset?.day_type;
            }
            if (string.IsNullOrWhiteSpace(prevRentType) || string.IsNullOrWhiteSpace(prevDayType))
            {
                return;
            }
            RentPrice? reserve = await FindCatalogPriceAsync(rental, prevDayType.Trim(), prevRentType.Trim(), "预约");
            if (reserve?.price == null || prev.amount <= reserve.price.Value)
            {
                return;
            }
            if (ContinueRentRules.UsesMultiDayFromFirstDay(await ShopNameOfRentalAsync(rental)))
                if (!await RepriceFlagshipContinuationDiscountAsync(rental, prev, reserve.price.Value)) return;
            double oldAmount = prev.amount;
            prev.amount = reserve.price.Value;
            prev.rent_price_id = reserve.id;
            prev.scene = RentSceneRules.Reserve;   // 封顶后上一天用的也是预约价
            prev.update_date = DateTime.Now;
            await _db.coreDataModLog.AddAsync(CoreDataModLog.CreateManualLog("RentDetail", "amount", prev.id, "系统续租",
                null, null, oldAmount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                prev.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                "连租按预约价封顶：" + prevDate.ToString("MM-dd") + " 的租金改为预约价"));
        }

        private async Task<bool> RepriceFlagshipContinuationDiscountAsync(Rental rental, Models.RentalDetail detail, double amount)
        {
            var discounts = await _db.discount.AsTracking().Where(d => d.valid == 1 && d.biz_type == "租赁"
                && d.biz_id == rental.id && d.sub_biz_type == "日租金" && d.sub_biz_id == detail.id).ToListAsync();
            var uses = await _db.coachCardUse.AsTracking().Where(u => u.biz_type == "租赁" && u.biz_id == rental.id
                && u.sub_biz_id == detail.id && u.status == CoachCardUse.StatusEffective).ToListAsync();
            double presetDiscount = rental.pricePresets.FirstOrDefault(p => p.rent_date.Date == detail.rental_date.Date)?.discount ?? 0;
            if (discounts.Any(d => d.ticket_code != null) || uses.Count > 1
                || (uses.Count == 1 && (discounts.Count != 1 || Math.Abs(discounts[0].amount - uses[0].discount_amount) > 0.001))
                || (presetDiscount > 0 && ((uses.Count == 1 && presetDiscount >= CoachCardRules.RentalDiscount(uses[0].mode_value, amount))
                    || (uses.Count == 0 && rental.coach_card_id != null)))
                || (uses.Count == 0 && discounts.Sum(d => d.amount) > amount)
                || await _db.orderPaymentRefund.AsNoTracking().AnyAsync(r => r.order_id == rental.order_id)
                || await _db.rentalBenefitSettlement.AsNoTracking().AnyAsync(s => s.order_id == rental.order_id)
                || await _db.rentalSeasonCardUse.AsNoTracking().AnyAsync(u => u.valid && u.rental_detail_id == detail.id)
                || await _db.punchCardUsed.AsNoTracking().AnyAsync(u => u.valid && u.order_id == rental.order_id && u.biz_type == "租赁" && u.biz_id == rental.id))
            {
                // 保留已有金额和优惠，但仍生成次日租金，避免一次异常造成后续租金永久漏记。
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("rental_detail", "续租待核对", detail.id,
                    ContinueRentRules.SystemContinueMemo, null, null, null, null, "租金优惠、退款或核销记录需要人工核对"));
                return false;
            }
            if (uses.Count == 0) return true;
            var use = uses[0];
            var discount = discounts[0];
            double updated = CoachCardRules.RentalDiscount(use.mode_value, amount);
            _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("discount", "amount", discount.id,
                ContinueRentRules.SystemContinueMemo, null, null,
                discount.amount.ToString(System.Globalization.CultureInfo.InvariantCulture),
                updated.ToString(System.Globalization.CultureInfo.InvariantCulture), "续租重算学员卡优惠"));
            discount.amount = updated; discount.update_date = DateTime.Now;
            use.base_amount = amount; use.discount_amount = updated;
            if (updated == 0)
            {
                discount.valid = 0; use.status = CoachCardUse.StatusReversed;
                use.reverse_date = DateTime.Now; use.reverse_reason = "续租后无学员卡优惠";
            }
            return true;
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Order>?>>> GetConfirmedRentOrder(string shop,
            DateTime startDate, DateTime endDate, string sessionKey, string sessionType = "wechat_mini_openid",
            bool includeOtherPaymentMethods = false, bool includePaymentMerchant = false, bool reportByRefundTime = false,
            bool includeHidden = false, bool includePackageOrders = false)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff.title_level == 50)
            {
                // 万龙对账账号：看万龙体验中心 + 万龙服务中心两家的租赁订单（2026-11-17 用户定，服务中心的租赁也要给万龙分账）
                shop = "万龙体验中心,万龙服务中心";
            }
            if (staff.title_level < 50)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            var reportDates = new RentalReportDateService(_db);
            DateTime reportStart = startDate.Date;
            DateTime reportEnd = !reportByRefundTime || endDate.Date == DateTime.MaxValue.Date
                ? DateTime.MaxValue : endDate.Date.AddDays(1);
            List<int>? reportOrderIds = reportByRefundTime ? await reportDates.CandidateOrderIdsAsync(reportStart, reportEnd) : null;
            List<Models.Order> orders = (await _orderHelper.GetCommonOrders(null, shop, null, null, "租赁",
                null, null, null, false, null, reportByRefundTime ? null : false, false, null, null,
                reportByRefundTime ? null : startDate, reportByRefundTime ? null : endDate,
                reportOrderIds: reportOrderIds))
                .OrderByDescending(o => o.biz_date).ToList();
            List<Models.Order> confirmedOrders = new List<Models.Order>();
            for (int i = 0; i < orders.Count; i++)
            {
                Models.Order order = orders[i];
                // 保留旧报表的复合订单范围；租赁订单报表显式请求时包含所有复合订单。
                if (reportByRefundTime && !includePackageOrders && order.is_package == 1
                    && !order.rentals.Any(r => !r.entertain && r.totalRentalAmount == 0))
                    continue;
                for (int j = 0; j < order.orderShares.Count; j++)
                {
                    OrderShare orderShare = order.orderShares[j];
                    for (int k = 0; k < orderShare.paymentShares.Count; k++)
                    {
                        PaymentShare pShare = orderShare.paymentShares[k];
                        pShare.payment = order.availablePayments.Where(p => p.id == pShare.payment_id).FirstOrDefault();
                    }
                }
                if (order.paidAmount > 0 && order.closed == 1 && order.close_date != null && (includeHidden || !order.hide))
                {
                    if ((staff.title_level == 50 && ((DateTime)order.close_date).Date < DateTime.Now.AddDays(-1).Date)
                        || staff.title_level > 50)
                    {
                        if (includeOtherPaymentMethods || order.availablePayments.All(p => p.pay_method == "微信支付" || p.pay_method == "支付宝"))
                        {
                            confirmedOrders.Add(order);
                        }
                    }
                }
            }
            if (reportByRefundTime)
            {
                await reportDates.SetReportDatesAsync(confirmedOrders);
                confirmedOrders = confirmedOrders.Where(o => o.reportSettlementAt >= reportStart && o.reportSettlementAt < reportEnd).ToList();
                var retailRows = confirmedOrders.SelectMany(o => o.retails ?? new List<Retail>()).ToList();
                var cardIds = retailRows.Where(r => r.punch_card_id.HasValue).Select(r => r.punch_card_id!.Value).Distinct().ToList();
                var retailIds = retailRows.Select(r => r.id).Distinct().ToList();
                if (retailIds.Count > 0)
                {
                    var cards = await _db.punchCard.AsNoTracking()
                        .Where(c => cardIds.Contains(c.id) || (c.source_retail_id.HasValue && retailIds.Contains(c.source_retail_id.Value)))
                        .Select(c => new { c.id, c.source_retail_id, c.is_refund }).ToListAsync();
                    var cardRefundStates = cards.ToDictionary(c => c.id, c => c.is_refund);
                    var sourceRefundStates = cards.Where(c => c.source_retail_id.HasValue)
                        .GroupBy(c => c.source_retail_id!.Value).ToDictionary(g => g.Key, g => g.Any(c => c.is_refund));
                    foreach (var retail in retailRows)
                        if (retail.punch_card_id.HasValue && cardRefundStates.TryGetValue(retail.punch_card_id.Value, out bool refunded))
                            retail.reportCardRefunded = refunded;
                        else if (sourceRefundStates.TryGetValue(retail.id, out bool sourceRefunded))
                            retail.reportCardRefunded = sourceRefunded;
                }
            }
            if (includePaymentMerchant)
            {
                var merchantIds = confirmedOrders.SelectMany(o => o.availablePayments)
                    .Where(p => p.pay_method != null && p.pay_method.Trim() == "微信支付" && p.mch_id.HasValue)
                    .Select(p => p.mch_id!.Value).Distinct().ToList();
                var merchants = await _db.wepayKeys.AsNoTracking().Where(k => merchantIds.Contains(k.id))
                    .Select(k => new { k.id, k.mch_id }).ToDictionaryAsync(k => k.id, k => k.mch_id);
                foreach (var payment in confirmedOrders.SelectMany(o => o.availablePayments))
                    if (payment.pay_method?.Trim() == "微信支付" && payment.mch_id.HasValue && merchants.TryGetValue(payment.mch_id.Value, out var number))
                        payment.reportMerchantNumber = number;
            }
            if (reportByRefundTime)
                return Ok(new { code = 0, message = "", data = confirmedOrders, reportDateMode = "refund", reportCardRefundStatusMode = "confirmed" });
            return Ok(new ApiResult<List<Models.Order>>()
            {
                code = 0,
                message = "",
                data = confirmedOrders
            });
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Order>?>>> CloseOrder()
        {
            OrderShareController _shareHelper = new OrderShareController(_db, _oriConfig, _httpContextAccessor);
            List<Models.Order> orders = await _db.order.Include(o => o.payments).ThenInclude(p => p.refunds)
                .Where(o => o.valid == 1 && o.closed == 0 && o.close_date == null && o.type == "租赁"
                && o.create_date.Date > DateTime.Parse("2025-10-01").Date).OrderByDescending(o => o.id)
                .AsNoTracking().ToListAsync();
            List<Models.Order> newList = new List<Models.Order>();
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            for (int i = 0; i < orders.Count; i++)
            {
                // 有押金要求但从未付款：废单，直接关闭（¥0 订单不在此处处理，走完整检查）
                if (orders[i].availablePayments.Count <= 0
                    && orders[i].paying_amount.HasValue && orders[i].paying_amount.Value > 0)
                {
                    orders[i].closed = 1;
                    orders[i].close_date = null;
                    orders[i].update_date = DateTime.Now;
                    _db.order.Entry(orders[i]).State = EntityState.Modified;
                    continue;
                }
                Models.Order order = await _orderHelper.GetOrder(orders[i].id);
                bool allSettled = true;
                for (int j = 0; order.rentals != null && j < order.rentals.Count; j++)
                {
                    if (order.rentals[j].settled != 1)
                    {
                        allSettled = false;
                    }
                }
                // 未足额收款不关单。paying_amount 表示「尚欠应收」：DealSuccessPaidOrder 在支付成功后会将其置 null（已收齐），
                // 故 null 或 <=0 视为已收齐、允许关单；仍为正值说明还有应收未到账，不关单。
                // 注意：不能用 paidAmount - paying_amount == 0 判定——支付成功后 paying_amount 恒为 null，
                // 会退化成「paidAmount==0」，导致任何已付款订单都永远关不掉（2026-06-21~ 全停关单的根因）。
                bool paymentFulfilled = order.paying_amount == null || Math.Round((double)order.paying_amount, 2) <= 0;
                bool finished = false;
                if (allSettled && paymentFulfilled)
                {
                    if (order.rentProperties == null && order.refundAmount > 0)
                    {
                        finished = true;
                    }
                    if (order.rentProperties != null && order.totalRentUnRefund != null && Math.Round((double)order.totalRentUnRefund, 2) == 0)
                    {
                        finished = true;
                    }
                }

                if (finished)
                {
                    order.closed = 1;
                    DateTime closeDate = DateTime.Now;
                    if (order.refundAmount > 0)
                    {
                        closeDate = order.availableRefunds[order.availableRefunds.Count - 1].create_date;
                    }
                    // 结算日期按本单有效租赁物的最后一次实际归还计算；缺少归还记录时保留原规则。
                    List<int> rentItemIds = order.rentals.SelectMany(r => r.rentItems)
                        .Select(item => item.id).ToList();
                    DateTime? lastReturn = await _db.rentItemLog
                        .Where(log => rentItemIds.Contains(log.rent_item_id) && log.valid == 1 && log.status == "已归还")
                        .MaxAsync(log => (DateTime?)log.create_date);
                    if (lastReturn.HasValue)
                    {
                        closeDate = lastReturn.Value;
                    }
                    order.close_date = closeDate;
                    order.update_date = DateTime.Now;
                    _db.order.Entry(order).State = EntityState.Modified;
                    newList.Add(order);
                    await CreateWanlongSharesAtClose(order, _shareHelper);
                }
            }
            await _db.SaveChangesAsync();
            return Ok(new ApiResult<List<Models.Order>>()
            {
                code = 0,
                message = "",
                data = newList
            });
        }
        public class ManualCloseResult
        {
            public int orderId { get; set; }
            public DateTime closeDate { get; set; }
            public int staffId { get; set; }
        }
        // 2026-11-02 用户定：万龙租赁的应分记录在关单时生成（不在退押金时生成），按最终的租金明细算；
        // 没有退款的单也要有。已经有分账记录的（可能手工调过金额）不动，免得重复生成。
        // 夜间关单和手动关单（CloseOrderByStaff）共用；失败只记日志，不影响订单已经关闭。
        [NonAction]
        private async Task CreateWanlongSharesAtClose(Models.Order order, OrderShareController _shareHelper)
        {
            try
            {
                if (WanlongDecemberShareService.Applies(order))
                {
                    await new WanlongDecemberShareService(_db).ProcessAtCloseAsync(order, DateTime.Now);
                    return;
                }
                if (order.type == "租赁" && WanlongShareRules.IsWanlongShop(order.shop) && order.hide == false
                    && order.paidAmount > 0)
                {
                    bool hasPaymentShare = await _db.paymentShare.AnyAsync(p => p.valid
                        && _db.orderShare.Any(s => s.id == p.share_id && s.valid && s.order_id == order.id));
                    if (!hasPaymentShare)
                    {
                        List<OrderShare> orderShares = await _shareHelper.CreateOrderShares(order);
                        for (int si = 0; si < orderShares.Count; si++)
                        {
                            await _shareHelper.CreatePaymentShare(orderShares[si]);
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // 以前这里是空 catch，失败了没人知道：订单关了却没有应分记录
                Console.WriteLine($"CloseOrder 生成万龙分账失败 order={order.id} {order.code}: {ex}");
            }
        }
        // 租赁订单详情页「订单关闭」按钮：满足 RentOrderCloseRules.CanManualClose 才能关，不可逆。
        // 订单变成了结关闭（closed = 1），close_date 记关闭时间；操作的员工记在审计日志（core_data_mod_log.staff_id，
        // 场景「订单关闭」），不动订单上的 staff_id（那是开单员工）。关单和写日志在同一个事务里。
        // 万龙体验中心、万龙服务中心的订单和夜间关单一样，随后生成应分记录。
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<ManualCloseResult?>>> CloseOrderByStaff(int orderId,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            ActionResult<ApiResult<ManualCloseResult?>> Fail(string message) => Ok(new ApiResult<ManualCloseResult?>()
            {
                code = 1,
                message = message,
                data = null
            });
            Staff? staff = string.IsNullOrWhiteSpace(sessionKey) ? null
                : await new StaffController(_db).GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < RentOrderCloseRules.MIN_STAFF_LEVEL)
            {
                return Fail("没有权限");
            }
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderHelper.GetOrder(orderId);
            if (order == null)
            {
                return Fail("没有找到订单");
            }
            if (order.closed == 1)
            {
                return Fail("订单已经关闭");
            }
            if (!RentOrderCloseRules.CanManualClose(order))
            {
                return Fail("订单还不满足关闭条件：需要全部退完押金，或无需退押金且全部租赁物都已归还");
            }
            DateTime now = DateTime.Now;
            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                // 只改还没关闭的这一行：并发点两次，只有一次能改成
                int updated = await _db.order.Where(o => o.id == orderId && o.closed == 0)
                    .ExecuteUpdateAsync(s => s.SetProperty(o => o.closed, 1)
                        .SetProperty(o => o.close_date, (DateTime?)now)
                        .SetProperty(o => o.update_date, (DateTime?)now));
                if (updated == 0)
                {
                    await tx.RollbackAsync();
                    return Fail("订单已经关闭");
                }
                await _db.coreDataModLog.AddAsync(new CoreDataModLog()
                {
                    table_name = "Order",
                    field_name = "closed",
                    key_value = order.id,
                    prev_value = "0",
                    current_value = "1",
                    staff_id = staff.id,
                    is_manual = 1,
                    manual_memo = "租赁订单详情页手动关闭订单",
                    scene = "订单关闭",
                    create_date = now
                });
                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }
            order.closed = 1;
            order.close_date = now;
            await CreateWanlongSharesAtClose(order, new OrderShareController(_db, _oriConfig, _httpContextAccessor));
            return Ok(new ApiResult<ManualCloseResult?>()
            {
                code = 0,
                message = "",
                data = new ManualCloseResult() { orderId = order.id, closeDate = now, staffId = staff.id }
            });
        }
        [NonAction]
        public async Task<List<Models.RentItem>> GetUnReturnedRentItems()
        {
            List<Models.RentItem> rentItems = await _db.rentItem
                .Include(r => r.logs.Where(l => l.valid == 1).OrderByDescending(l => l.id)).ThenInclude(l => l.staff)
                .Where(r => r.valid == 1 && r.logs.Count > 0)
                .Include(r => r.rental).ThenInclude(r => r.order).ThenInclude(o => o.member)
                    .ThenInclude(m => m.memberSocialAccounts)
                .Include(r => r.category).OrderBy(r => r.id)
                .Where(r => r.rental.valid == 1 && r.rental.order.valid == 1 && r.rental.order.is_test == 0)
                .AsSplitQuery().AsNoTracking().OrderByDescending(r => r.id).ToListAsync();
            List<Models.RentItem> unreturned = rentItems
                .Where(r => r.status != "已归还" && r.status != "已更换" && r.status != "未发放" && r.noNeed == false)
                .ToList();

            // 对齐订单明细手机号口径：确保未归还列表里的 order.contact_num 至少等于 order.customerCell。
            for (int i = 0; i < unreturned.Count; i++)
            {
                Models.Order? order = unreturned[i].rental?.order;
                if (order == null)
                {
                    continue;
                }
                string normalizedCell = (order.customerCell ?? "").Trim();
                if (string.IsNullOrWhiteSpace(normalizedCell)
                    && order.member != null
                    && order.member.memberSocialAccounts != null)
                {
                    MemberSocialAccount? msaCell = order.member.memberSocialAccounts
                        .Where(m => m.valid == 1 && m.type.Trim().Equals(MemberSocialAccount.TYPE_CELL))
                        .OrderByDescending(m => m.id)
                        .FirstOrDefault();
                    if (msaCell != null && !string.IsNullOrWhiteSpace(msaCell.num))
                    {
                        normalizedCell = msaCell.num.Trim();
                    }
                }
                if (string.IsNullOrWhiteSpace(order.contact_num) && !string.IsNullOrWhiteSpace(normalizedCell))
                {
                    order.contact_num = normalizedCell;
                }
            }
            return unreturned;
        }
        [HttpGet]
        public async Task<ActionResult<List<Models.CategoryRentItem>?>> GetUnReturnedRentItemsByStaff(
            string? shop, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.RentItem>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            if (shop != null)
            {
                shop = Util.UrlDecode(shop);
            }
            // shop 可以是逗号分隔的多个店名（联合查询）；单个店名或不带时和以前一样
            var (allShops, shopList) = SnowmeetApi.Helpers.ShopFilter.ForQuery(shop);
            List<Models.RentItem> list = (await GetUnReturnedRentItems())
                .Where(l => allShops || shopList.Contains((l.rental.order.shop ?? "").Trim())).ToList();
            var g = list.GroupBy(r => r.category_id).Select(g => new { category_id = g.Key, items = g.ToList() }).OrderByDescending(g => g.items.Count).ToList();
            List<CategoryRentItem> finalList = new List<CategoryRentItem>();
            for (int i = 0; i < g.Count; i++)
            {
                CategoryRentItem item = new CategoryRentItem()
                {
                    category_id = (int)g[i].category_id,
                    category = g[i].items[0].category,
                    items = g[i].items
                };
                finalList.Add(item);
            }
            return Ok(new ApiResult<List<Models.CategoryRentItem>>()
            {
                code = 0,
                message = "",
                data = finalList
            });
        }
        [NonAction]
        public async Task<List<Models.Order>?> GetOrdersFuzzy(string key)
        {
            key = key.ToLower();
            List<Models.RentCategory> categories = await _db.rentCategory
                .Include(c => c.rentItems.Where(i => i.valid == 1)).ThenInclude(r => r.rental)
                .ThenInclude(o => o.order).ThenInclude(o => o.staff)
                .Where(c => c.valid == 1 && c.name != null && c.name.ToLower().IndexOf(key) >= 0)
                .AsNoTracking().ToListAsync();
            // 老数据编号写在 name，新发放的装备编号存在 code（name 为空），两处都要比对。
            List<Models.RentItem> items = await _db.rentItem.Where(r => r.valid == 1
                    && ((r.name != null && r.name.ToLower().IndexOf(key) >= 0)
                        || (r.code != null && r.code.ToLower().IndexOf(key) >= 0)))
                .Include(r => r.rental).ThenInclude(o => o.order).ThenInclude(o => o.staff)
                .AsNoTracking().ToListAsync();
            List<Models.Order> orders = new List<Models.Order>();
            for (int i = 0; i < categories.Count; i++)
            {
                for (int j = 0; categories[i].rentItems != null && j < categories[i].rentItems.Count; j++)
                {
                    Models.Order order = categories[i].rentItems[j].rental.order;
                    if (!orders.Any(o => o.id == order.id) && order.valid == 1)
                    {
                        orders.Add(order);
                    }
                }
            }
            for (int i = 0; i < items.Count; i++)
            {
                Models.Order order = items[i].rental.order;
                if (!orders.Any(o => o.id == order.id) && order.valid == 1)
                {
                    orders.Add(order);
                }
            }
            return orders.OrderByDescending(o => o.id).ToList();
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<Models.Order>?>>> GetOrdersFuzzyByStaff(string key,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            List<Models.Order>? orders = await GetOrdersFuzzy(key);
            return Ok(new ApiResult<List<Models.Order>?>()
            {
                code = 0,
                message = "",
                data = orders
            });
        }
        [NonAction]
        public async Task<List<RentCategory>> GetChangeCompatibleCategory(int categoryId)
        {
            RentCategory? oriCategory = await _db.rentCategory.Where(c => c.id == categoryId)
                .Include(c => c.priceList).AsNoTracking().FirstOrDefaultAsync();
            string oriCode = oriCategory.code;
            string fatherCode = oriCode.Substring(0, oriCode.Length - 2);
            if (fatherCode == "")
            {
                return new List<RentCategory>() { oriCategory };
            }
            RentCategory? fatherCategory = await _db.rentCategory.Where(c => c.code == fatherCode)
                .AsNoTracking().FirstOrDefaultAsync();
            if (fatherCategory == null)
            {
                return new List<RentCategory>() { oriCategory };
            }
            oriCategory.father = fatherCategory;
            List<RentCategory> children = new List<RentCategory>();
            children.Add(oriCategory);
            List<RentCategory> others = await _db.rentCategory.Where(c => c.id != oriCategory.id
                && c.code.Length == oriCategory.code.Length && c.code.StartsWith(fatherCode))
                .Include(c => c.priceList)
                .AsNoTracking().ToListAsync();
            if (oriCategory.father.code != "07" && oriCategory.father.code != "08" && oriCategory.father.code != "09")
            {
                for (int i = 0; i < others.Count; i++)
                {
                    RentCategory otherCategory = others[i];

                    RentPrice oriPrice = oriCategory.priceList.Where(p => p.shop_id == 10 && p.valid == 1 && p.scene == "门市"
                        && p.day_type == "平日" && p.rent_type == "日场").FirstOrDefault();
                    RentPrice otherPrice = otherCategory.priceList.Where(p => p.shop_id == 10 && p.valid == 1 && p.scene == "门市"
                        && p.day_type == "平日" && p.rent_type == "日场").FirstOrDefault();
                    if (otherPrice.price <= oriPrice.price)
                    {
                        otherCategory.father = oriCategory.father;
                        children.Add(otherCategory);
                    }
                }
            }
            return children;
        }
        [HttpGet("{categoryId}")]
        public async Task<ActionResult<ApiResult<RentCategory>>> QueryChangeCompatibleCategory(int categoryId)
        {
            List<RentCategory> children = await GetChangeCompatibleCategory(categoryId);
            return Ok(new ApiResult<List<RentCategory>>()
            {
                code = 0,
                message = "",
                data = children
            });
        }
        [NonAction]
        public async Task<Models.RentItem> ChangeRentItem(Models.RentItem oriItem,
            Models.RentItem newItem, int? staffId, string? scene = null)
        {
            newItem.pickup_shop = oriItem.pickup_shop;
            newItem.pick_type = oriItem.pick_type;
            newItem.valid = 0;
            newItem.category = null;
            newItem.rental = null;
            newItem.logs = null;
            await _db.AddAsync(newItem);
            int i = await _db.SaveChangesAsync();
            if (i != 1)
            {
                return null;
            }
            //DateTime nowDate = DateTime.Now;
            RentItemLog oriLog = new RentItemLog()
            {
                rent_item_id = oriItem.id,
                status = Models.RentItem.RentItemStatus.已更换.ToString(),
                staff_id = staffId,
                member_id = null,
                valid = 1,
                create_date = DateTime.Now
            };
            await _db.rentItemLog.AddAsync(oriLog);
            RentItemLog newLog = new RentItemLog()
            {
                rent_item_id = newItem.id,
                status = Models.RentItem.RentItemStatus.已发放.ToString(),
                staff_id = staffId,
                member_id = null,
                valid = 1,
                create_date = DateTime.Now
            };
            await _db.rentItemLog.AddAsync(newLog);
            
            oriItem.update_date = DateTime.Now;
            oriItem.next_id = newItem.id;
            _db.rentItem.Entry(oriItem).State = EntityState.Modified;
            newItem.prev_id = oriItem.id;
            newItem.valid = 1;
            newItem.update_date = DateTime.Now;
            _db.rentItem.Entry(newItem).State = EntityState.Modified;
            CoreDataModLog dataLog = CoreDataModLog.CreateManualLog("rent_item", "id", oriItem.id, scene, null, staffId,
                oriItem.id.ToString(), newItem.id.ToString(), "更换租赁物");
            await _db.coreDataModLog.AddAsync(dataLog);
            await _db.SaveChangesAsync();
            _db.rentItem.Entry(newItem).State = EntityState.Detached;
            _db.rentItem.Entry(oriItem).State = EntityState.Detached;
            _db.rentItemLog.Entry(oriLog).State = EntityState.Detached;
            _db.rentItemLog.Entry(newLog).State = EntityState.Detached;
            await _db.SaveChangesAsync();
            return newItem;
        }
        [HttpPost("{oriRentItemId}")]
        public async Task<ActionResult<ApiResult<Rental?>>> ChangeRentItemByStaff([FromRoute] int oriRentItemId, [FromBody] Models.RentItem newRentItem,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Rental?>()
                {
                    code = 0,
                    message = "",
                    data = null
                });
            }
            Models.RentItem oriRentItem = await _db.rentItem.Where(r => r.id == oriRentItemId)
                .Include(r => r.logs).AsNoTracking().FirstOrDefaultAsync();
            if (oriRentItem == null || oriRentItem.category_id == null
                || newRentItem == null || newRentItem.category_id == null)
            {
                return Ok(new ApiResult<Rental?>()
                {
                    code = 1,
                    message = "非法租赁物",
                    data = null
                });
            }
            newRentItem.rental_id = oriRentItem.rental_id;
            List<RentCategory> othersCategory = await GetChangeCompatibleCategory((int)oriRentItem.category_id);
            if (othersCategory.Where(r => r.id == newRentItem.category_id).ToList().Count == 0)
            {
                return Ok(new ApiResult<Rental?>()
                {
                    code = 1,
                    message = "分类不符",
                    data = null
                });
            }
            if (oriRentItem.status != Models.RentItem.RentItemStatus.已发放.ToString())
            {
                return Ok(new ApiResult<Rental?>()
                {
                    code = 1,
                    message = "状态不对",
                    data = null
                });
            }
            Models.RentItem changedItem = await ChangeRentItem(oriRentItem, newRentItem, staff.id, "租赁详情页更换租赁物");
            if (changedItem == null)
            {
                return Ok(new ApiResult<Rental?>()
                {
                    code = 1,
                    message = "更换失败",
                    data = null
                });
            }
            Rental rental = await GetRental((int)changedItem.rental_id);
            return Ok(new ApiResult<Rental?>()
            {
                code = 0,
                message = "",
                data = rental
            });
        }
        [HttpGet("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> AppendRental(int orderId, string sessionKey,
            int? categoryId = null, int? packageId = null, int? rentProductId = null, string sessionType = "wechat_mini_openid")
        {
            // 分类/套餐二选一；两者都不传 = 无码物品（建无分类空白草稿）；都传则冲突
            if (categoryId != null && packageId != null)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "参数冲突",
                    data = null
                });
            }

            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            OrderController _orderHelper = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderHelper.GetOrder(orderId);
            if (order.type != "租赁")
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "订单类型不符",
                    data = null
                });
            }
            if (packageId != null)
            {
                order = await AppendPackage(order, (int)packageId);
            }
            else if (categoryId != null)
            {
                order = await AppendCategory(order, (int)categoryId, rentProductId);
            }
            else
            {
                order = await AppendBlank(order);
            }
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [NonAction]
        public async Task<Models.Order> AppendBlank(Models.Order order)
        {
            // 无码物品：建一个无分类草稿 rental + 一个 noCode 主项 rentItem（category_id=null）。
            // 前端加载后默认展开，用户点卡片「分类」行选定品类后由组件联动拉价格 / 重建附件（同开单无码物品流程）。
            Models.Rental rental = new Rental()
            {
                id = 0,
                order_id = order.id,
                start_date = DateTime.Now,
                category_id = null,
                valid = 1,
                appending = true,
                name = "",
                guaranty = 0,
                expectDays = 1,
                pick_type = "立即租赁",
                create_date = DateTime.Now
            };
            Models.RentItem item = new Models.RentItem()
            {
                id = 0,
                rental_id = rental.id,
                category_id = null,
                valid = 1,
                noCode = true,
                is_associate = false,
                pick_type = "立即租赁",
                atOnce = true,
                create_date = DateTime.Now
            };
            rental.rentItems.Add(item);
            await _db.rental.AddAsync(rental);
            await _db.SaveChangesAsync();
            order.appendingRentals.Add(rental);
            return order;
        }
        [NonAction]
        public async Task<Models.Order> AppendCategory(Models.Order order, int categoryId, int? rentProductId = null)
        {
            Shop shop = await _db.shop.Where(s => s.name == order.shop).FirstOrDefaultAsync();

            string dayType = "平日";
            string scene = "门市";
            DateTime nowDate = DateTime.Now.Date;
            switch (nowDate.DayOfWeek)
            {
                case DayOfWeek.Sunday:
                case DayOfWeek.Saturday:
                    dayType = "周末";
                    break;
                default:
                    break;
            }
            RentPrice price = await FindCatalogPriceAsync(new Rental { order_id = order.id, category_id = categoryId }, dayType, "日场", scene);
            RentCategory category = await _db.rentCategory.Where(c => c.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
            // 搜索单品选中具体租赁物时，取其 barcode/name 填主项编码（同开单 onAddSingleProduct）
            RentProduct rentProduct = null;
            if (rentProductId != null)
            {
                rentProduct = await _db.rentProduct.Where(p => p.id == rentProductId).AsNoTracking().FirstOrDefaultAsync();
            }
            Models.Rental rental = new Rental()
            {
                id = 0,
                order_id = order.id,
                start_date = DateTime.Now,
                category_id = categoryId,
                valid = 1,
                appending = true,
                name = category.name,
                guaranty = category.deposit,
                expectDays = 1,
                pick_type = "立即租赁",
                create_date = DateTime.Now
            };
            RentalPricePreset preset = new RentalPricePreset()
            {
                id = 0,
                rental_id = rental.id,
                rent_type = price.rent_type,
                rent_date = DateTime.Now.Date,
                price = (double)price.price,
                discount = 0,
                day_type = dayType,
                scene = scene
            };
            rental.pricePresets = new List<RentalPricePreset>() { preset };

            Models.RentItem item = new Models.RentItem()
            {
                id = 0,
                category_id = categoryId,
                //category = category,
                class_name = category?.name,
                rental_id = rental.id,
                valid = 1,
                noCode = (rentProduct == null),
                name = rentProduct != null ? rentProduct.name : null,
                code = rentProduct != null ? rentProduct.barcode : null,
                rent_product_id = rentProduct != null ? (int?)rentProduct.id : null,
                pick_type = "立即租赁",
                atOnce = true,
                create_date = DateTime.Now
            };
            rental.rentItems.Add(item);
            await _db.rental.AddAsync(rental);
            await _db.SaveChangesAsync();
            item.category = category;

            _db.rental.Entry(rental).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            rental.priceList = await _db.rentPrice.Where(p => (p.valid == 1 && p.category_id == categoryId && p.shop_id == shop.id))
                .AsNoTracking().ToListAsync();

            order.appendingRentals.Add(rental);
            return order;
        }
        [NonAction]
        public async Task<Models.Order> AppendPackage(Models.Order order, int packageId)
        {
            RentPackage package = await _db.rentPackage
                .Include(p => p.rentPackageCategoryList).ThenInclude(c => c.rentCategory)
                .Where(p => p.id == packageId).AsNoTracking().FirstOrDefaultAsync();
            Shop shop = await _db.shop.Where(s => s.name == order.shop).FirstOrDefaultAsync();
            string dayType = "平日";
            string scene = "门市";
            DateTime nowDate = DateTime.Now.Date;
            switch (nowDate.DayOfWeek)
            {
                case DayOfWeek.Sunday:
                case DayOfWeek.Saturday:
                    dayType = "周末";
                    break;
                default:
                    break;
            }
            RentPrice price = await FindCatalogPriceAsync(new Rental { order_id = order.id, package_id = packageId }, dayType, "日场", scene);

            Models.Rental rental = new Rental()
            {
                id = 0,
                name = package.name,
                order_id = order.id,
                start_date = DateTime.Now,
                package_id = packageId,
                valid = 1,
                appending = true,
                guaranty = package.deposit,
                expectDays = 1,
                pick_type = "立即租赁",
                create_date = DateTime.Now
            };
            RentalPricePreset preset = new RentalPricePreset()
            {
                id = 0,
                rental_id = rental.id,
                rent_type = price.rent_type,
                rent_date = DateTime.Now.Date,
                price = (double)price.price,
                discount = 0,
                day_type = dayType,
                scene = scene
            };
            rental.pricePresets = new List<RentalPricePreset>() { preset };
            for (int i = 0; i < package.rentPackageItemCategories.Count; i++)
            {
                Models.RentItem item = new Models.RentItem()
                {
                    id = 0,
                    rental_id = rental.id,
                    category_id = package.rentPackageItemCategories[i].categories[0].id,
                    //category = package.rentPackageItemCategories[i].categories[0],
                    valid = 1,
                    noCode = true,
                    pick_type = "立即租赁",
                    atOnce = true,
                    create_date = DateTime.Now
                };
                rental.rentItems.Add(item);
            }
            await _db.rental.AddAsync(rental);
            await _db.SaveChangesAsync();
            for (int i = 0; i < rental.rentItems.Count; i++)
            {
                Models.RentItem item = rental.rentItems[i];
                item.category = (package.rentPackageCategoryList.Where(c => c.category_id == item.category_id).FirstOrDefault()).rentCategory;
                item.class_name = item.category?.name;
            }
            _db.rental.Entry(rental).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            rental.priceList = await _db.rentPrice.Where(p => p.package_id == packageId && p.valid == 1 && p.shop_id == shop.id)
                .AsNoTracking().ToListAsync();

            order.appendingRentals.Add(rental);
            return order;
        }
        [HttpGet("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> RemoveAppendingRental(int rentalId,
            string sessionKey, string sessionType = "wechat_mini_openid")
        {
            return await RentalBenefitRefundLock.Run(_db, async () =>
            {
                var orderId = await _db.rental.AsNoTracking().Where(r => r.id == rentalId).Select(r => r.order_id).FirstOrDefaultAsync();
                if (orderId == null) return Ok(new ApiResult<Models.Order> { code = 1, message = "追加项不存在" });
                return await RentAppendOrderLock.Run(_db, orderId.Value, async () =>
                {
                    await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                    var result = await RemoveAppendingRentalCore(rentalId, sessionKey, sessionType);
                    await transaction.CommitAsync();
                    return result;
                });
            });
        }
        [NonAction]
        private async Task<ActionResult<ApiResult<Models.Order>>> RemoveAppendingRentalCore(int rentalId,
            string sessionKey, string sessionType)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            Rental rental = await _db.rental
                .Where(r => r.id == rentalId && r.appending != null && r.append_commit_time == null)
                .AsNoTracking().FirstOrDefaultAsync();
            if (rental == null) return Ok(new ApiResult<Models.Order> { code = 1, message = "追加项不存在或已生效" });
            rental.valid = 0;
            _db.rental.Entry(rental).State = EntityState.Modified;
            // 清掉该追加项的押金应收记录（已确认待支付项可能已建 Guaranty），避免删除后残留虚账
            List<Models.Guaranty> gs = await _db.guaranty
                .Where(g => g.valid == 1 && g.order_id == rental.order_id && g.biz_type == "租赁" && g.biz_id == rental.id)
                .ToListAsync();
            var targetGuarantyIds = gs.Select(g => g.id).ToArray();
            var transferStarted = await _db.guarantyTransfer.AsNoTracking()
                .Where(t => t.order_id == rental.order_id && t.valid == 1 && targetGuarantyIds.Contains(t.target_guaranty_id))
                .Select(t => (DateTime?)t.create_date).MinAsync();
            if (transferStarted.HasValue && await _db.orderPayment.AsNoTracking().AnyAsync(p => p.order_id == rental.order_id
                && p.valid == 1 && p.create_date >= transferStarted.Value && (p.status == "待支付" || p.status == "支付成功")))
                return Ok(new ApiResult<Models.Order> { code = 1, message = "追加支付尚未取消或已支付，请先处理支付再删除" });
            await new GuarantyTransferService(_db).ReverseAsync((int)rental.order_id, targetGuarantyIds);
            for (int gi = 0; gi < gs.Count; gi++)
            {
                gs[gi].valid = 0;
                gs[gi].update_date = DateTime.Now;
                _db.guaranty.Entry(gs[gi]).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            Models.Order order = await _orderH.GetOrder((int)rental.order_id);
            // 主单还没生效时，待支付金额是主单自己的押金，不能被追加项重算覆盖
            if (!RentAppendRules.MainOrderEffective(order))
            {
                return Ok(new ApiResult<Models.Order>()
                {
                    code = 0,
                    message = "",
                    data = order
                });
            }
            // 重算订单待支付金额 = 剩余待支付追加项的未支付 Guaranty 合计（删光则置 0）
            double remainPay = 0;
            for (int ri = 0; order.appendingRentals != null && ri < order.appendingRentals.Count; ri++)
            {
                Rental ar = order.appendingRentals[ri];
                for (int gj = 0; ar.guaranties != null && gj < ar.guaranties.Count; gj++)
                {
                    if (ar.guaranties[gj].valid == 1 && ar.guaranties[gj].payStatus == "未支付")
                    {
                        remainPay += (double)ar.guaranties[gj].amount;
                    }
                }
            }
            order.paying_amount = remainPay > 0 ? remainPay : 0;
            _db.order.Entry(order).State = EntityState.Modified;
            await _db.SaveChangesAsync();
            order = await _orderH.GetOrder((int)rental.order_id);
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<GuarantyTransferService.Quote>>> GetAppendDepositQuote(int orderId,
            [FromBody] List<Rental> appendings, string sessionKey, string sessionType = "wechat_mini_openid")
        {
            var staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
                return Ok(new ApiResult<GuarantyTransferService.Quote> { code = 1, message = "没有权限" });
            var order = await new OrderController(_db, _oriConfig, _httpContextAccessor).GetOrder(orderId);
            if (order == null || order.type != "租赁")
                return Ok(new ApiResult<GuarantyTransferService.Quote> { code = 1, message = "订单不存在" });
            if (appendings == null || appendings.Any(r => r == null || r.order_id != orderId))
                return Ok(new ApiResult<GuarantyTransferService.Quote> { code = 1, message = "追加项不属于当前订单" });
            var quote = await new GuarantyTransferService(_db).CalculateAsync(order, appendings);
            return Ok(new ApiResult<GuarantyTransferService.Quote> { code = 0, data = quote });
        }

        [HttpPost("{orderId}")]
        public async Task<ActionResult<ApiResult<Models.Order>>> SaveAppendings([FromRoute] int orderId, [FromBody] List<Rental> appendings,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid", [FromQuery] bool commit = true,
            [FromQuery] double? expectedOffset = null)
        {
            if (!commit) return await RentAppendOrderLock.Run(_db, orderId,
                () => SaveAppendingsCore(orderId, appendings, sessionKey, sessionType, false, null));
            return await RentalBenefitRefundLock.Run(_db, () => RentAppendOrderLock.Run(_db, orderId, async () =>
            {
                await using var transaction = await _db.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable);
                await SnowmeetApi.Services.Tickets.MiniTicketTransaction.Lock(_db, "snowmeet:mini-ticket:issuance");
                var result = await SaveAppendingsCore(orderId, appendings, sessionKey, sessionType, true, expectedOffset);
                await transaction.CommitAsync();
                return result;
            }));
        }
        [NonAction]
        private async Task<ActionResult<ApiResult<Models.Order>>> SaveAppendingsCore(int orderId, List<Rental> appendings,
            string sessionKey, string sessionType, bool commit, double? expectedOffset)
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<Models.Order>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            OrderController _orderH = new OrderController(_db, _oriConfig, _httpContextAccessor);
            var mainOrder = await _orderH.GetOrder(orderId);
            if (mainOrder == null || !ValidCrossShopRentals(mainOrder.shop, appendings))
                return Ok(new ApiResult<Models.Order> { code = 1, message = "异店领取门店不符合开单门店规则", data = null });
            if (commit && !RentAppendRules.MainOrderEffective(mainOrder))
            {
                return Ok(new ApiResult<Models.Order>()
                {
                    code = 1,
                    message = "主单还没有付款，不能确认追加，请先完成付款",
                    data = null
                });
            }
            if (appendings == null || appendings.Any(r => r == null
                || (r.guaranty.HasValue && (!double.IsFinite(r.guaranty.Value) || r.guaranty.Value < 0))
                || (r.guaranty_discount.HasValue && (!double.IsFinite(r.guaranty_discount.Value) || r.guaranty_discount.Value < 0))
                || (r.guaranty_discount ?? 0) > (r.guaranty ?? 0)))
                return Ok(new ApiResult<Models.Order> { code = 1, message = "追加押金或减免金额无效" });
            if (commit)
            {
                var availability = new RentProductAvailability(_db);
                foreach (var rental in appendings)
                foreach (var item in rental.rentItems ?? new List<Models.RentItem>())
                    if (!item.noNeed && (item.rent_product_id != null || !item.noCode)
                        && await availability.IsBlockedForOpenRentalAsync(item.rent_product_id, item.code,
                            item.atOnce && rental.start_date > DateTime.Now ? DateTime.Now : rental.start_date ?? DateTime.Now, DateTime.Now, item.category_id))
                        return Ok(new ApiResult<Models.Order> { code = 1, message = "该租赁物暂不可用" });
            }
            if (commit && expectedOffset.HasValue)
            {
                var preview = await new GuarantyTransferService(_db).CalculateAsync(mainOrder, appendings);
                if (!double.IsFinite(expectedOffset.Value) || Math.Round(expectedOffset.Value, 2) != Math.Round(preview.offset, 2))
                    return Ok(new ApiResult<Models.Order> { code = 1, message = "可抵扣押金已变化，请重新确认" });
            }
            // 自动保存和确认追加只能操作仍未确认的草稿，防止迟到请求把已确认记录改回草稿。
            {
                var requestedIds = appendings.Where(r => r != null && r.order_id == orderId).Select(r => r.id).ToArray();
                int validDraftCount = await _db.rental.AsNoTracking().CountAsync(r => requestedIds.Contains(r.id)
                    && r.order_id == orderId && r.valid == 1 && r.appending == true && r.append_commit_time == null);
                if (requestedIds.Length != appendings.Count || requestedIds.Distinct().Count() != requestedIds.Length || validDraftCount != requestedIds.Length)
                    return Ok(new ApiResult<Models.Order> { code = 1, message = "追加项已确认或不存在，请刷新订单" });
            }
            for (int i = 0; i < appendings.Count; i++)
            {
                if (orderId == appendings[i].order_id)
                {
                    await SaveAppendingRental(appendings[i], commit);
                }
            }
            Models.Order order = await _orderH.GetOrder(orderId);
            if (commit)
            {
                await new GuarantyTransferService(_db).ApplyAsync(order, appendings, staff.id);
                order = await _orderH.GetOrder(orderId);
            }
            // commit=false：实时保存草稿（只持久化字段，保持 appending=true，不提交/不生效/不算应付）
            if (commit)
            {
            double appendPayAmount = 0;
            for (int i = 0; order.appendingRentals != null && i < order.appendingRentals.Count; i++)
            {
                Rental rental = order.appendingRentals[i];
                for (int j = 0; rental.guaranties != null && j < rental.guaranties.Count; j++)
                {
                    Models.Guaranty guaranty = rental.guaranties[j];
                    if (guaranty.valid == 1 && guaranty.payStatus == "未支付")
                    {
                        appendPayAmount += (double)guaranty.amount;
                    }
                }
                double guarantyAmount = 0;
                if (rental.guaranty != null)
                {
                    guarantyAmount = (double)rental.guaranty;
                }
                if (rental.guaranty_discount != null)
                {
                    guarantyAmount = guarantyAmount - (double)rental.guaranty_discount;
                }
                bool coveredByDeposit = rental.guaranties != null && rental.guaranties.Any(g => g.valid == 1)
                    && rental.guaranties.Where(g => g.valid == 1).All(g => g.payStatus == "支付完成");
                if (rental.noGuaranty || guarantyAmount == 0 || coveredByDeposit)
                {
                    rental.appending = false;
                    rental.append_commit_time = DateTime.Now;
                    _db.rental.Entry(rental).State = EntityState.Modified;
                    await _db.SaveChangesAsync();
                    _db.rental.Entry(rental).State = EntityState.Detached;
                    for (int k = 0; rental.rentItems != null && k < rental.rentItems.Count; k++)
                    {
                        _db.rentItem.Entry(rental.rentItems[k]).State = EntityState.Detached;
                    }
                    await _db.SaveChangesAsync();
                    await EffectRental(rental.id, staff.id);
                }
            }
            if (appendPayAmount > 0)
            {
                order.paying_amount = appendPayAmount;
                _db.order.Entry(order).State = EntityState.Modified;
            }
            await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<Models.Order>()
            {
                code = 0,
                message = "",
                data = order
            });
        }
        [NonAction]
        public async Task<Rental> SaveAppendingRental(Rental rental, bool commit = true)
        {
            // 同一草稿的自动保存可能并发，配套项和价目可能一直以 id=0 重复提交。
            var saveLock = AppendSaveLocks[(int)((uint)rental.id % (uint)AppendSaveLocks.Length)];
            await saveLock.WaitAsync();
            try
            {
                rental.priceList = new List<RentPrice>();
                rental.appending = commit ? false : true;
                rental.update_date = DateTime.Now;
                var presets = rental.pricePresets ?? new List<RentalPricePreset>();
                var presetIds = presets.Where(p => p != null && p.id > 0).Select(p => p.id).ToHashSet();
                var savedPresets = presets.Any(p => p != null && p.id == 0)
                    ? await _db.rentalPricePreset.AsNoTracking().Where(p => p.rental_id == rental.id).OrderBy(p => p.id).ToListAsync()
                    : new List<RentalPricePreset>();
                foreach (var preset in presets)
                {
                    if (preset == null) continue;
                    if (preset.id == 0)
                    {
                        var existing = savedPresets.FirstOrDefault(p => !presetIds.Contains(p.id) && p.rent_date.Date == preset.rent_date.Date);
                        if (existing != null) { preset.id = existing.id; presetIds.Add(existing.id); }
                    }
                    preset.rental_id = rental.id;
                    preset.rental = null;
                    if (preset.id == 0) await _db.rentalPricePreset.AddAsync(preset);
                    else _db.rentalPricePreset.Entry(preset).State = EntityState.Modified;
                }
                var items = rental.rentItems ?? new List<Models.RentItem>();
                var itemIds = items.Where(i => i != null && i.id > 0).Select(i => i.id).ToHashSet();
                var savedAssociates = items.Any(i => i != null && i.id == 0 && i.is_associate && i.category_id != null)
                    ? await _db.rentItem.AsNoTracking().Where(i => i.rental_id == rental.id && i.valid == 1 && i.is_associate)
                        .OrderBy(i => i.id).ToListAsync()
                    : new List<Models.RentItem>();
                foreach (var item in items)
                {
                    if (item == null) continue;
                    if (item.id == 0 && item.is_associate && item.category_id != null)
                    {
                        var existing = savedAssociates.FirstOrDefault(i => !itemIds.Contains(i.id) && i.category_id == item.category_id);
                        if (existing != null) { item.id = existing.id; itemIds.Add(existing.id); }
                    }
                    item.rental_id = rental.id;
                    // 分类对象只供显示，含 IgnoreCycles 序列化留下的 null 引用，不能作为 EF 新实体图保存。
                    item.category = null;
                    item.rental = null;
                    item.logs = new List<RentItemLog>();
                    if (item.id == 0) await _db.rentItem.AddAsync(item);
                    else _db.rentItem.Entry(item).State = EntityState.Modified;
                }
                // 押金应收记录只在确认提交时建/改。
                if (commit) await SyncRentalGuaranty(rental);
                _db.rental.Entry(rental).State = EntityState.Modified;
                await _db.SaveChangesAsync();
                _db.rental.Entry(rental).State = EntityState.Detached;
                foreach (var item in items)
                    if (item != null) _db.rentItem.Entry(item).State = EntityState.Detached;
                await _db.SaveChangesAsync();
                return rental;
            }
            finally
            {
                saveLock.Release();
            }
        }
        // 依据 rental.guaranty - guaranty_discount 同步未支付的 Guaranty 记录（>0 建/改，否则置 valid=0）。
        // 仅暂存改动，由调用方负责 SaveChangesAsync。
        [NonAction]
        public async Task SyncRentalGuaranty(Rental rental)
        {
            if (rental.noGuaranty != true)
            {
                double gAmount = Math.Round((rental.guaranty ?? 0) - (rental.guaranty_discount ?? 0), 2);
                Models.Guaranty? guaranty = await _db.guaranty
                    .Where(g => g.valid == 1 && g.order_id == rental.order_id && g.biz_type == "租赁" && g.biz_id == rental.id)
                    .AsNoTracking().FirstOrDefaultAsync();
                if (gAmount > 0)
                {
                    if (guaranty == null)
                    {
                        guaranty = new Models.Guaranty()
                        {
                            order_id = rental.order_id,
                            biz_type = "租赁",
                            biz_id = rental.id,
                            amount = gAmount,
                            valid = 1,
                            create_date = DateTime.Now
                        };
                        await _db.guaranty.AddAsync(guaranty);
                    }
                    else
                    {
                        if (guaranty.payStatus == "未支付")
                        {
                            guaranty.amount = gAmount;
                            guaranty.update_date = DateTime.Now;
                            _db.guaranty.Entry(guaranty).State = EntityState.Modified;
                        }
                    }
                }
                else
                {
                    if (guaranty != null)
                    {
                        guaranty.valid = 0;
                        guaranty.update_date = DateTime.Now;
                        _db.guaranty.Entry(guaranty).State = EntityState.Modified;
                    }
                }
            }
        }
        // 员工在订单详情页调整某 rental 的押金（仅未支付押金；已支付须走退款）。amount=0 即全免。
        [HttpPost("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> UpdateRentalGuarantyByStaff(
            [FromRoute] int rentalId, [FromQuery] double amount, [FromQuery] string scene,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "没有权限", data = null });
            }
            if (amount < 0)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "押金不能为负", data = null });
            }
            scene = Util.UrlDecode(scene);
            Models.Rental rental = await GetRental(rentalId);
            if (rental == null)
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "无此租赁", data = null });
            }
            Models.Guaranty existingGuaranty = null;
            for (int i = 0; rental.guaranties != null && i < rental.guaranties.Count; i++)
            {
                Models.Guaranty g = rental.guaranties[i];
                if (g.valid == 1 && g.biz_type == "租赁" && g.biz_id == rentalId)
                {
                    existingGuaranty = g;
                    break;
                }
            }
            if (existingGuaranty != null && existingGuaranty.payStatus != "未支付")
            {
                return Ok(new ApiResult<Models.Rental?>() { code = 1, message = "押金已支付，请走退款流程", data = null });
            }
            if (rental.guaranty == null)
            {
                rental.guaranty = 0;
            }
            rental.guaranty_discount = (double)rental.guaranty - amount;
            _db.rental.Entry(rental).State = EntityState.Modified;
            await SyncRentalGuaranty(rental);
            await _db.SaveChangesAsync();
            _db.rental.Entry(rental).State = EntityState.Detached;
            List<Models.Guaranty> orderGuaranties = await _db.guaranty
                .Where(g => g.valid == 1 && g.order_id == rental.order_id)
                .Include(g => g.guarantyPayments).ThenInclude(p => p.payment)
                .AsNoTracking().ToListAsync();
            double payAmount = 0;
            for (int i = 0; i < orderGuaranties.Count; i++)
            {
                if (orderGuaranties[i].payStatus == "未支付")
                {
                    payAmount += (double)orderGuaranties[i].amount;
                }
            }
            Models.Order order = await _db.order.Where(o => o.id == rental.order_id).AsNoTracking().FirstOrDefaultAsync();
            if (order != null)
            {
                order.paying_amount = payAmount;
                _db.order.Entry(order).State = EntityState.Modified;
                await _db.SaveChangesAsync();
            }
            return Ok(new ApiResult<Models.Rental?>()
            {
                code = 0,
                message = "",
                data = await GetRental(rentalId)
            });
        }
        [HttpPost("{packageId}")]
        public async Task<ActionResult<ApiResult<RentPackage>>> UpdatePackageRentItemCategories([FromRoute] int packageId,
            [FromBody] List<RentPackageItemCategories> rentItemCategories,
            [FromQuery] string sessionKey, [FromQuery] string sessionType = "wechat_mini_openid")
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<RentPackage>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentPackage package = await _db.rentPackage.Where(p => p.id == packageId).AsNoTracking().FirstOrDefaultAsync();
            package.item_count = rentItemCategories.Count;
            _db.rentPackage.Entry(package).State = EntityState.Modified;
            List<RentPackageCategory> existingCategories = await _db.rentPackageCategory
                .Where(c => c.package_id == packageId && c.valid).AsNoTracking().ToListAsync();
            for (int i = 0; i < existingCategories.Count; i++)
            {
                existingCategories[i].valid = false;
                existingCategories[i].update_date = DateTime.Now;
                _db.rentPackageCategory.Entry(existingCategories[i]).State = EntityState.Modified;
            }
            for (int i = 0; i < rentItemCategories.Count; i++)
            {
                RentPackageItemCategories itemC = rentItemCategories[i];
                for (int j = 0; j < itemC.categories.Count; j++)
                {
                    RentPackageCategory packageCategory = new RentPackageCategory()
                    {
                        id = 0,
                        package_id = packageId,
                        item_index = itemC.itemIndex,
                        category_id = itemC.categories[j].id,
                        valid = true,
                        update_date = DateTime.Now,
                        create_date = DateTime.Now
                    };
                    await _db.rentPackageCategory.AddAsync(packageCategory);
                }
            }
            await _db.SaveChangesAsync();
            return await GetRentPackage(packageId);
        }
        [HttpGet]
        public async Task<ActionResult<ApiResult<List<ShopRentPackage>>>> GetShopRentPackages(string? key = null)
        {
            List<Shop> shops = await _db.shop.AsNoTracking().ToListAsync();
            List<ShopRentPackage> shopPackages = new List<ShopRentPackage>();
            for (int i = 0; i < shops.Count; i++)
            {
                List<RentPackage> packages = await _db.rentPackage
                    .Where(p => p.shop == shops[i].name && p.valid == 1 && (key == null || p.name.IndexOf(key) >= 0))
                    .AsNoTracking().ToListAsync();
                if (packages != null && packages.Count > 0)
                {
                    ShopRentPackage srp = new ShopRentPackage()
                    {
                        shop = shops[i],
                        rentPackages = packages
                    };
                    shopPackages.Add(srp);
                }
            }
            List<RentPackage> oldPackages = await _db.rentPackage
                    .Where(p => p.shop == null && p.valid == 1 && (key == null || p.name.IndexOf(key) >= 0))
                    .AsNoTracking().ToListAsync();
            ShopRentPackage srpOld = new ShopRentPackage()
            {
                shop = null,
                rentPackages = oldPackages
            };
            shopPackages.Add(srpOld);
            shopPackages = shopPackages.OrderByDescending(p => p.rentPackages.Count).ToList();
            return Ok(new ApiResult<List<ShopRentPackage>>()
            {
                code = 0,
                message = "",
                data = shopPackages
            });
        }
        [NonAction]
        public async Task<List<RentCategoryAssociate>> SetAssociateCategories(int categoryId, List<RentCategory> associateCategories)
        {
            List<RentCategoryAssociate> oldListAll = await _db.rentCategoryAssociate
                .Where(c => c.category_id == categoryId).AsNoTracking().ToListAsync();
            for (int i = 0; i < oldListAll.Count; i++)
            {
                RentCategoryAssociate associate = oldListAll[i];
                if (associateCategories.Where(c => c.id == associate.category_id).ToList().Count > 0)
                {
                    if (!associate.valid)
                    {
                        associate.valid = true;
                        associate.update_date = DateTime.Now;
                        _db.rentCategoryAssociate.Entry(associate).State = EntityState.Modified;
                    }
                }
                else
                {
                    if (associate.valid)
                    {
                        associate.valid = false;
                        associate.update_date = DateTime.Now;
                        _db.rentCategoryAssociate.Entry(associate).State = EntityState.Modified;
                    }
                }

            }
            for (int i = 0; i < associateCategories.Count; i++)
            {
                RentCategory category = associateCategories[i];
                RentCategoryAssociate asso = oldListAll.Where(o => o.associate_id == category.id).FirstOrDefault();
                if (asso == null)
                {
                    asso = new RentCategoryAssociate()
                    {
                        id = 0,
                        category_id = categoryId,
                        associate_id = category.id,
                        create_date = DateTime.Now
                    };
                    await _db.rentCategoryAssociate.AddAsync(asso);
                }
                else
                {
                    if (!asso.valid)
                    {
                        asso.valid = true;
                        asso.update_date = DateTime.Now;
                        _db.rentCategoryAssociate.Entry(asso).State = EntityState.Modified;
                    }
                }
            }
            await _db.SaveChangesAsync();
            return await _db.rentCategoryAssociate.Include(c => c.category)
                .Where(c => c.category_id == categoryId && c.valid).AsNoTracking().ToListAsync();
        }
        [HttpPost("{categoryId}")]
        public async Task<ActionResult<ApiResult<RentCategory?>>> SetAssociateCategoriesByStaff([FromRoute] int categoryId,
            [FromBody] List<RentCategory> categories, [FromQuery] string sessionKey, [FromQuery] string? sessionType = "wechat_mini_openid")
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<RentCategory?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            RentCategory category = await _db.rentCategory.Where(c => c.id == categoryId).AsNoTracking().FirstOrDefaultAsync();
            if (category == null)
            {
                return Ok(new ApiResult<RentCategory?>()
                {
                    code = 1,
                    message = "未找到品类",
                    data = null
                });
            }
            List<RentCategoryAssociate> assoList = await SetAssociateCategories(categoryId, categories);
            category.associateCategories = assoList;
            return Ok(new ApiResult<RentCategory>()
            {
                code = 0,
                message = "",
                data = category
            });
        }
        [NonAction]
        public async Task<Models.Rental> UpdateRentalDetails(int rentalId, List<Models.RentalDetail> details, int staffId, string? scene = null)
        {
            Models.Rental rental = await _db.rental.Where(r => r.id == rentalId).AsNoTracking().FirstOrDefaultAsync();
            List<Models.RentalDetail> oriList = await _db.rentalDetail.Where(d => d.rental_id == rentalId)
                .Include(d => d.discounts).OrderBy(d => d.rental_date).AsNoTracking().ToListAsync();
            for (int i = 0; i < details.Count; i++)
            {
                Models.RentalDetail detail = details[i];
                if (detail.id == 0)
                {
                    if (detail._filledOthersDiscountAmount != null && detail._filledOthersDiscountAmount > 0)
                    {
                        Discount discount = new Discount()
                        {
                            order_id = rental.order_id,
                            amount = (double)detail._filledOthersDiscountAmount,
                            biz_id = rentalId,
                            biz_type = "租赁",
                            sub_biz_id = detail.id,
                            valid = 1,
                            create_date = DateTime.Now
                        };
                        detail.discounts = new List<Discount>() { discount };
                    }
                    detail.rental_id = rentalId;
                    await _db.rentalDetail.AddAsync(detail);
                }
                else
                {
                    if (detail.valid == 0)
                    {
                        for (int k = 0; detail.availableDiscounts != null && k < detail.availableDiscounts.Count; k++)
                        {
                            Discount discount = detail.availableDiscounts[k];
                            discount.valid = 0;
                            discount.update_date = DateTime.Now;
                            _db.discount.Entry(discount).State = EntityState.Modified;
                        }
                    }
                    Models.RentalDetail oriDetail = oriList.Where(d => d.id == detail.id).FirstOrDefault();
                    // 旧版小程序回传的明细没有 scene 字段：沿用库里原来的门市/预约，不能被冲成空
                    if (string.IsNullOrWhiteSpace(detail.scene))
                    {
                        detail.scene = oriDetail.scene;
                    }
                    if (oriDetail.othersDiscountAmount != detail._filledOthersDiscountAmount)
                    {
                        for (int j = 0; j < oriDetail.discounts.Count; j++)
                        {
                            Discount oriDiscount = oriDetail.discounts[j];
                            oriDiscount.valid = 0;
                            oriDiscount.update_date = DateTime.Now;
                            _db.discount.Entry(oriDiscount).State = EntityState.Modified;
                        }

                        if (detail._filledOthersDiscountAmount != null && detail._filledOthersDiscountAmount > 0)
                        {
                            Discount discount = new Discount()
                            {
                                order_id = rental.id,
                                amount = (double)detail._filledOthersDiscountAmount,
                                biz_id = rentalId,
                                biz_type = "租赁",
                                sub_biz_id = detail.id,
                                valid = 1,
                                create_date = DateTime.Now
                            };
                            await _db.discount.AddAsync(discount);
                        }

                    }
                    List<CoreDataModLog> dataLogs = Util.GetUpdateDifferenceLog<Models.RentalDetail>(oriDetail, detail, null, staffId, scene);
                    for (int j = 0; j < dataLogs.Count; j++)
                    {
                        await _db.coreDataModLog.AddAsync(dataLogs[j]);
                    }
                    _db.rentalDetail.Entry(detail).State = EntityState.Modified;
                }
            }
            await _db.SaveChangesAsync();
            return await GetRental(rentalId);
        }
        [HttpPost("{rentalId}")]
        public async Task<ActionResult<ApiResult<Models.Rental?>>> UpdateRentalDetailsByStaff([FromRoute] int rentalId,
            [FromBody] List<Models.RentalDetail> details, [FromQuery] string sessionKey, [FromQuery] string? sessionType = "wechat_mini_openid",
            [FromQuery] string? scene = null)
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<Models.Rental?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });
            }
            List<Models.RentalDetail> newList = new List<Models.RentalDetail>();
            for (int i = 0; i < details.Count; i++)
            {
                if (details[i].id != 0 || details[i].valid == 1)
                {
                    newList.Add(details[i]);
                }
            }
            Models.Rental rental = await UpdateRentalDetails(rentalId, newList, staff.id, scene);
            return Ok(new ApiResult<Models.Rental?>()
            {
                code = 0,
                message = "",
                data = rental
            });
        }
        [NonAction]
        public async Task<List<RentItemLog>> GetRentItemLog(int itemId)
        {
            Models.RentItem item = await _db.rentItem.Include(r => r.logs).ThenInclude(l => l.staff)
            .Where(r => r.id == itemId).AsNoTracking().FirstOrDefaultAsync();
            if (item.prev_id != null)
            {
                List<Models.RentItem> prevItems = await GetRentItemChangesLog(item);
                for(int i = 0; i < prevItems.Count; i++)
                {
                    Models.RentItem prevItem = prevItems[i];
                    prevItem.logs = await _db.rentItemLog.Where(l => l.rent_item_id == prevItem.id)
                        .Include(l => l.staff).AsNoTracking().ToListAsync();
                    for(int j = 0; j < prevItem.logs.Count; j++)
                    {
                        item.logs.Add(prevItem.logs[j]);
                    }
                }
            }
            return item.logs.OrderBy(l => l.rent_item_id).OrderBy(l => l.id).ToList();
        }
        [HttpGet("{itemId}")]
        public async Task<ActionResult<ApiResult<List<RentItemLog>?>>> GetRentItemLogByStaff(int itemId,
            string sessionKey, string? sessionType = "wechat_mini_openid" )
        {
            StaffController _staffHelper = new StaffController(_db);
            Staff staff = await _staffHelper.GetStaffBySessionKey(sessionKey, sessionType);
            if (staff == null || staff.title_level < 100)
            {
                return Ok(new ApiResult<List<RentItemLog>?>()
                {
                    code = 1,
                    message = "没有权限",
                    data = null
                });    
            }
            List<RentItemLog> logs = await GetRentItemLog(itemId);
            return Ok(new ApiResult<List<RentItemLog>?>()
            {
                code = 0,
                message = "",
                data = logs
            });
        }
            
    }
}
