using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SnowmeetApi.Controllers;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Tests;

/// <summary>
/// 订单按顾客手机尾号查询。租赁、零售以前数据库查询不带尾号，把整个时间段的订单连明细全读出来再在内存里筛，很慢；
/// 养护以前只认会员的手机号，订单上只留了联系电话（散客）或会员只有联系号码的单查不到。
/// 现在数据库里先按尾号缩小范围；最终结果仍由 OrderQueryRules.FilterByCustomerCellSuffix 决定，查到的单和以前一样。
/// 口径（同 Order.customerCell）：订单有联系电话只看联系电话；没有才看会员的手机号，再没有看联系号码。
/// </summary>
public class OrderCellTailQueryTests
{
    private const string Wanlong = "万龙服务中心";
    private static readonly DateTime Now = DateTime.Now;

    // 订单号 → 说明见 Seed
    private const int ContactOnly = 1, MemberCell = 2, MemberContactNum = 3, VoidedCell = 4,
        ContactOverridesMember = 5, CellWithSpaces = 6, TwoCells = 7, EmptyContact = 8, NoPhone = 9;

    private static MemberSocialAccount Account(string type, string num, int valid = 1)
        => new() { type = type, num = num, valid = valid, memo = "" };

    private static async Task Seed(CoachFixture f, string type)
    {
        void Member(int id, params MemberSocialAccount[] accounts)
        {
            var m = new Member { id = id, real_name = "顾客" + id, gender = "" };
            foreach (var a in accounts) m.memberSocialAccounts.Add(a);
            f.Db.member.Add(m);
        }
        void Order(int id, int? memberId, string? contactNum)
            => f.Db.order.Add(new Order { id = 7000 + id, type = type, shop = Wanlong, valid = 1, is_test = 0, member_id = memberId,
                contact_num = contactNum, biz_date = Now.AddHours(-1), create_date = Now.AddHours(-1), pay_option = "普通" });

        Member(901, Account("cell", "13800002222"));
        Member(902, Account("contact", "13900003333"));
        Member(903, Account("cell", "13700004444", valid: 0));
        Member(904, Account("cell", "13600005555"));
        Member(905, Account("cell", "13500006666 "));
        Member(906, Account("cell", "13400007777"), Account("cell", "13400008888"));
        Member(907, Account("cell", "13300009999"));
        Member(908, Account("wechat_mini_openid", "openid-ending-1111"));

        Order(ContactOnly, null, "13800001111");
        Order(MemberCell, 901, null);
        Order(MemberContactNum, 902, null);
        Order(VoidedCell, 903, null);
        Order(ContactOverridesMember, 904, "13100001212");
        Order(CellWithSpaces, 905, null);
        Order(TwoCells, 906, null);
        Order(EmptyContact, 907, "");
        Order(NoPhone, 908, null);
        await f.Db.SaveChangesAsync();
    }

    private static async Task<List<Order>> Load(CoachFixture f, string type, string? cell)
    {
        var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
        return await ctl.GetCommonOrders(null, null, null, null, type, Now.AddDays(-30).Date, Now.Date, cell: cell);
    }

    private static List<int> Numbers(IEnumerable<Order> orders) => orders.Select(o => o.id - 7000).OrderBy(n => n).ToList();

    [Theory]
    [InlineData("租赁", "1111", new[] { ContactOnly })]
    [InlineData("租赁", "2222", new[] { MemberCell })]
    [InlineData("租赁", "3333", new[] { MemberContactNum })]
    [InlineData("租赁", "4444", new int[0])]                       // 作废的手机号
    [InlineData("租赁", "5555", new int[0])]                       // 订单有联系电话时不看会员手机号
    [InlineData("租赁", "1212", new[] { ContactOverridesMember })]
    [InlineData("租赁", "6666", new[] { CellWithSpaces })]
    [InlineData("租赁", " 2222 ", new[] { MemberCell })]
    [InlineData("租赁", "9999", new int[0])]                       // 联系电话是空字符串：和以前一样查不到
    [InlineData("零售", "1111", new[] { ContactOnly })]
    [InlineData("零售", "2222", new[] { MemberCell })]
    [InlineData("零售", "5555", new int[0])]
    [InlineData("养护", "1111", new[] { ContactOnly })]             // 以前查不到：没有会员
    [InlineData("养护", "2222", new[] { MemberCell })]
    [InlineData("养护", "3333", new[] { MemberContactNum })]        // 以前查不到：只有联系号码
    [InlineData("养护", "1212", new[] { ContactOverridesMember })]
    [InlineData("养护", "4444", new int[0])]
    [InlineData("养护", "5555", new int[0])]
    public async Task LoaderReadsOnlyOrdersWithThatPhoneTail(string type, string tail, int[] expected)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Seed(f, type);

        Assert.Equal(expected.ToList(), Numbers(await Load(f, type, tail)));
    }

    [Theory]
    [InlineData("租赁", null)]
    [InlineData("租赁", "")]
    [InlineData("租赁", "  ")]
    [InlineData("零售", null)]
    [InlineData("养护", null)]
    public async Task WithoutATailEveryOrderIsStillLoaded(string type, string? tail)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Seed(f, type);

        Assert.Equal(9, (await Load(f, type, tail)).Count);
    }

    // 数据库条件只缩小范围：对每个尾号，最终列出的单必须和「全部读出再按原规则筛」完全一样。
    [Theory]
    [InlineData("租赁")]
    [InlineData("零售")]
    [InlineData("养护")]
    public async Task ListShowsTheSameOrdersAsFilteringEverythingInMemory(string type)
    {
        await using var f = await CoachFixture.Create(withPricing: false);
        await Seed(f, type);
        var all = await Load(f, type, null);

        foreach (var tail in new[] { "1111", "1212", "2222", "3333", "4444", "5555", "6666", "7777", "8888", "9999", "0000", "22", "13" })
        {
            var ctl = new OrderController(f.NewContext(), f.Config, new HttpContextAccessor());
            var result = await ctl.GetOrdersByStaffPaged(null, null, type, null, Now.AddDays(-30).Date, Now.Date, "session-7", null,
                cell: tail, pageIndex: 1, pageSize: 50);
            var api = (ApiResult<OrderController.PagedOrderResult>)((OkObjectResult)result.Result!).Value!;
            Assert.Equal(0, api.code);

            Assert.Equal(tail + ":" + string.Join(",", Numbers(OrderQueryRules.FilterByCustomerCellSuffix(all, tail))),
                tail + ":" + string.Join(",", Numbers(api.data!.items)));
        }
    }
}
