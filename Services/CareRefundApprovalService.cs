using System.Linq;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services;

public static class CareRefundApprovalService
{
    public const string ApprovalRequired = "养护已开始，请提交退款申请，等待店长授权";

    public static async Task<bool> RequiresApprovalAsync(ApplicationDBContext db, int orderId, int staffLevel)
    {
        if (staffLevel >= 200) return false;
        if (!await db.order.AsNoTracking().AnyAsync(o => o.id == orderId && o.valid == 1 && o.type == "养护")) return false;
        var tasks = await (from t in db.careTask.AsNoTracking()
                           join c in db.care.AsNoTracking() on t.care_id equals c.id
                           where c.order_id == orderId select t).ToListAsync();
        return !CareRefundClosureService.HasOnlySafetyWork(tasks);
    }
}
