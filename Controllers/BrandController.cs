using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Controllers
{
    /// <summary>品牌列表页的接口。所有店员能看，改名、合并、隐藏只给系统管理员。</summary>
    [Route("api/[controller]/[action]")]
    [ApiController]
    public class BrandController : ControllerBase
    {
        private const int VIEW_LEVEL = 100;
        private const int MANAGE_LEVEL = 300;

        private readonly ApplicationDBContext _db;
        private readonly BrandAdminService _service;

        public BrandController(ApplicationDBContext db)
        {
            _db = db;
            _service = new BrandAdminService(db);
        }

        [HttpGet]
        public Task<ActionResult<ApiResult<BrandAdminList>>> GetBrandAdminList(string type, string sessionKey,
            string sessionType = "wechat_mini_openid")
            => RunAsync(sessionKey, sessionType, VIEW_LEVEL, async staff =>
            {
                bool canManage = staff.title_level >= MANAGE_LEVEL;
                // 隐藏的品牌只有系统管理员看得到
                return new BrandAdminList { canManage = canManage, brands = await _service.ListAsync(type, canManage) };
            });

        [HttpPost]
        public Task<ActionResult<ApiResult<BrandAdminRow>>> RenameBrand([FromBody] RenameBrandRequest request,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => RunAsync(sessionKey, sessionType, MANAGE_LEVEL,
                staff => _service.RenameAsync(request.id, request.brandName, request.chineseName, staff.id));

        [HttpPost]
        public Task<ActionResult<ApiResult<BrandAdminRow>>> SetBrandHidden([FromBody] SetBrandHiddenRequest request,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => RunAsync(sessionKey, sessionType, MANAGE_LEVEL,
                staff => _service.SetHiddenAsync(request.id, request.hidden, staff.id));

        [HttpGet]
        public Task<ActionResult<ApiResult<BrandMergePreview>>> PreviewMerge(int fromId, int toId, string sessionKey,
            string sessionType = "wechat_mini_openid")
            => RunAsync(sessionKey, sessionType, MANAGE_LEVEL, _ => _service.PreviewMergeAsync(fromId, toId));

        [HttpPost]
        public Task<ActionResult<ApiResult<BrandMergeResult>>> MergeBrand([FromBody] MergeBrandRequest request,
            string sessionKey, string sessionType = "wechat_mini_openid")
            => RunAsync(sessionKey, sessionType, MANAGE_LEVEL,
                staff => _service.MergeAsync(request.fromId, request.toId, staff.id));

        private async Task<ActionResult<ApiResult<T>>> RunAsync<T>(string sessionKey, string sessionType, int level,
            Func<Staff, Task<T>> action) where T : class
        {
            Staff staff = await Util.GetStaffBySessionKey(_db, Util.UrlDecode(sessionKey ?? ""), sessionType);
            if (staff == null || staff.title_level < level)
            {
                return Ok(new ApiResult<T> { code = 1, message = "没有权限" });
            }
            try
            {
                return Ok(new ApiResult<T> { code = 0, message = "", data = await action(staff) });
            }
            catch (BrandAdminException ex)
            {
                return Ok(new ApiResult<T> { code = 1, message = ex.Message });
            }
        }
    }
}
