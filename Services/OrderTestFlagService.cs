using System;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Models;
using SnowmeetApi.Services.Share;

namespace SnowmeetApi.Services
{
    /// <summary>
    /// 订单详情页把订单设为测试 / 营业。测试单不计入营业数据（报表都按 is_test 实时筛），
    /// 另外有几处是存下来的，改标记时要跟着改：养护首单标记、万龙 12 月起租赁单的隐匿、餐饮自助收款会话里的测试标记。
    /// 权限由接口检查。改回营业时不放开隐匿、不补生成分账：那两件事按关单规则和人工决定。
    /// </summary>
    public class OrderTestFlagService
    {
        public static readonly string[] OrderTypes = { "租赁", "养护", "餐饮", "零售" };
        private const string Scene = "订单详情页设置测试订单";
        private readonly ApplicationDBContext _db;

        public OrderTestFlagService(ApplicationDBContext db)
        {
            _db = db;
        }

        /// <summary>返回 null 表示成功（含本来就是这个状态），否则是给店员看的原因。</summary>
        public async Task<string?> SetAsync(int orderId, bool isTest, int staffId)
        {
            Order? order = await _db.order.AsNoTracking().FirstOrDefaultAsync(o => o.id == orderId && o.valid == 1);
            if (order == null)
            {
                return "没有找到订单";
            }
            string type = order.type?.Trim() ?? "";
            if (!OrderTypes.Contains(type))
            {
                return "这类订单不支持设置测试";
            }
            int next = isTest ? 1 : 0;
            if (order.is_test == next)
            {
                return null;
            }

            await using (var tx = await _db.Database.BeginTransactionAsync())
            {
                DateTime now = DateTime.Now;
                int changed = await _db.order.Where(o => o.id == orderId && o.is_test != next)
                    .ExecuteUpdateAsync(u => u.SetProperty(o => o.is_test, next).SetProperty(o => o.update_date, now));
                if (changed != 1)
                {
                    return null;       // 别人刚改成了同样的状态
                }
                _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "is_test", orderId, Scene,
                    order.member_id, staffId, order.is_test.ToString(), next.ToString(), null));

                // 万龙 12 月起的租赁单：测试单保持隐匿；自动分账已经成功的不能隐匿（库里有触发器拦）。
                if (isTest && !order.hide && WanlongDecemberShareService.Applies(order)
                    && !await new WanlongDecemberShareService(_db).HasSucceededAutoShareAsync(orderId))
                {
                    await _db.order.Where(o => o.id == orderId).ExecuteUpdateAsync(u => u.SetProperty(o => o.hide, true));
                    _db.coreDataModLog.Add(CoreDataModLog.CreateManualLog("Order", "hide", orderId, Scene,
                        order.member_id, staffId, "0", "1", null));
                }

                if (type == "餐饮" && order.order_source == RestaurantOrder.OrderSource)
                {
                    var session = await _db.restaurantSelfPaySession.AsTracking().FirstOrDefaultAsync(s => s.order_id == orderId);
                    // 旧版会话的 tables_json 是数组，没有测试标记，不动
                    if (session != null && (session.tables_json == null || session.tables_json.TrimStart().StartsWith("{")))
                    {
                        JsonObject node = session.tables_json == null
                            ? new JsonObject { ["version"] = 2, ["tables"] = new JsonArray() }
                            : JsonNode.Parse(session.tables_json)!.AsObject();
                        node["isTest"] = isTest;
                        session.tables_json = node.ToJsonString();
                    }
                }

                await _db.SaveChangesAsync();
                await tx.CommitAsync();
            }

            if (type == "养护")
            {
                await CareFirstOrderService.TryReconcileAsync(_db, order.member_id);
            }
            return null;
        }
    }
}
