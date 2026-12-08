using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using SnowmeetApi.Controllers;
using SnowmeetApi.Controllers.IntroducerShare;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Models.Users;
using SnowmeetApi.Services.Ops;
using SnowmeetApi.Services.Share;
using Xunit;

namespace SnowmeetApi.Tests
{
    /// <summary>
    /// 雪票购物车：一个订单、一笔付款、每张票一条 ski_pass（张数都是 1，供应商一单只能 1 张）。
    /// 重点是钱：订单总额 = 各张当天价格之和；退一张只退这一张的成交价，退款记到这张票上；
    /// 取消一张不能让另几张票的赠券作废。
    /// </summary>
    public class SkipassCartTests
    {
        static readonly DateTime D0 = DateTime.Today.AddDays(2);
        static readonly DateTime D1 = DateTime.Today.AddDays(3);

        // ---------------- 纯规则 ----------------

        [Fact]
        public void 购物车校验_空_坏手机号_缺姓名_超上限_都不通过()
        {
            Assert.NotNull(SkipassCartRules.Validate(null));
            Assert.NotNull(SkipassCartRules.Validate(new List<SkipassCartItem>()));
            Assert.Equal("请填写正确的手机号", SkipassCartRules.Validate(new[] { Item(901, "12345") }));
            Assert.Equal("请填写姓名", SkipassCartRules.Validate(new[] { Item(901, "13501177897", name: " ") }));
            Assert.Equal("张数不正确", SkipassCartRules.Validate(new[] { Item(901, "13501177897", count: 0) }));
            Assert.Equal("票种不正确", SkipassCartRules.Validate(new[] { Item(0, "13501177897") }));
            Assert.Null(SkipassCartRules.Validate(new[] { Item(901, "13501177897", count: 10) }));
            Assert.Contains("最多订 10 张", SkipassCartRules.Validate(new[] { Item(901, "13501177897", count: 6), Item(902, "13501177897", count: 5) }));
        }

        [Fact]
        public void 购物车展开_每条按张数拆成1张_顺序不变()
        {
            var expanded = SkipassCartRules.Expand(new[] { Item(901, "13501177897", count: 2), Item(902, "13900139000") });
            Assert.Equal(new[] { 901, 901, 902 }, expanded.Select(x => x.productId).ToArray());
            Assert.All(expanded, x => Assert.Equal(1, x.count));
        }

        [Theory]
        [InlineData("QJ_XP_261031_00002_ZF_02", 1, 8354, "QJ_XP_261031_00002_ZF_02")]       // 一单一张：沿用付款单号
        [InlineData("QJ_XP_261031_00002_ZF_02", 4, 8354, "QJ_XP_261031_00002_ZF_02_P8354")] // 购物车：每张票各用各的单号
        [InlineData("QJ_XP_261031_00002_ZF_02", 4, 8355, "QJ_XP_261031_00002_ZF_02_P8355")]
        public void 向供应商下单的我方单号_多张票的订单每张票各用各的(string outTradeNo, int passes, int skipassId, string expect)
        {
            Assert.Equal(expect, SkipassSaleRules.SupplierSourceId(outTradeNo, passes, skipassId));
        }

        [Fact]
        public void 同一个订单的几张票我方单号互不相同()
        {
            var ids = new[] { 8354, 8355, 8356, 8357 }.Select(i => SkipassSaleRules.SupplierSourceId("PAY_01", 4, i)).ToList();
            Assert.Equal(4, ids.Distinct().Count());
        }

        [Theory]
        [InlineData(3, 309, 927, 309)]   // 一单三张：只退这一张的成交价
        [InlineData(2, 389.5, 779, 389.5)]
        [InlineData(1, 309, 309, 309)]   // 一单一张：沿用整笔支付额
        [InlineData(1, 100, 309, 309)]   // 老订单成交价和支付额不一致时保持原来的整笔退
        public void 一张票退多少(int passesInOrder, double dealPrice, double paymentAmount, double expect)
        {
            Assert.Equal(expect, SkipassSaleRules.RefundAmountFor(passesInOrder, dealPrice, paymentAmount));
        }

        [Theory]
        [InlineData(-2, 1, "万龙", null, null, null, true)]
        [InlineData(-2, 1, "万龙", "", null, null, true)]
        [InlineData(-2, 1, "万龙", "123", null, null, false)]  // 供应商那边已经有订单，要人工处理
        [InlineData(1, 1, "万龙", null, null, null, false)]
        [InlineData(-2, 0, "万龙", null, null, null, false)]
        [InlineData(-2, 1, "南山", null, null, null, false)]
        [InlineData(-2, 1, "万龙", null, 1, null, false)]
        [InlineData(-2, 1, "万龙", null, null, 309.0, false)]
        public void 预订失败的票是否自动退款(int isCancel, int valid, string resort, string? reserveNo, int? haveRefund, double? refundAmount, bool expect)
        {
            Assert.Equal(expect, SkipassSaleRules.NeedsAutoRefundForFailedBooking(isCancel, valid, resort, reserveNo, haveRefund, refundAmount));
        }

        // ---------------- 下单 ----------------

        [Fact]
        public async Task 新客人雪票结算创建微信会员并关联订单_重复下单复用会员()
        {
            await using var f = await Fixture.Create();
            await using (var seed = f.NewContext())
            {
                seed.miniSession.Add(new MiniSession { session_key = "new-session", session_type = "wechat_mini_openid",
                    wechat_openid = "new-openid", wechat_unionid = "new-unionid", valid = 1, expire_date = DateTime.Now.AddHours(1) });
                await seed.SaveChangesAsync();
            }
            int memberId;
            await using (var db = f.NewContext())
            {
                var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "new-session");
                var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value);
                memberId = Assert.IsType<int>(order.member_id);
                Assert.Equal(memberId, (await db.skiPass.AsNoTracking().SingleAsync(p => p.order_id == order.id)).member_id);
            }
            await using (var db = f.NewContext())
            {
                var member = await db.member.AsNoTracking().SingleAsync(m => m.id == memberId);
                Assert.Equal(0, member.is_admin); Assert.Equal(0, member.is_staff); Assert.Equal(0, member.is_manager);
                Assert.Equal(memberId, (await db.miniSession.SingleAsync(s => s.session_key == "new-session")).member_id);
                Assert.Equal(2, await db.memberSocialAccount.CountAsync(a => a.member_id == memberId && a.valid == 1));
                Assert.Equal(0, await db.memberSocialAccount.CountAsync(a => a.member_id == memberId && a.type == "cell"));
                var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "new-session");
                Assert.Equal(memberId, Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value).member_id);
                Assert.Equal(2, await db.memberSocialAccount.CountAsync(a => a.member_id == memberId && a.valid == 1));
            }
        }

        [Fact]
        public async Task 雪票结算按UnionId复用已有会员并绑定微信()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.memberSocialAccount.Add(new MemberSocialAccount { member_id = 11, type = "wechat_unionid", num = "existing-union", valid = 1 });
            db.miniSession.Add(new MiniSession { session_key = "union-session", session_type = "wechat_mini_openid", wechat_openid = "new-openid",
                wechat_unionid = "existing-union", valid = 1, expire_date = DateTime.Now.AddHours(1) });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "union-session");
            Assert.Equal(11, Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value).member_id);
            Assert.Equal(11, (await db.miniSession.AsNoTracking().SingleAsync(s => s.session_key == "union-session")).member_id);
            Assert.Single(await db.memberSocialAccount.AsNoTracking().Where(a => a.num == "new-openid" && a.member_id == 11).ToListAsync());
        }

        [Fact]
        public async Task 雪票结算复用员工历史微信会员()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.miniSession.Add(new MiniSession { session_key = "job-session", session_type = "wechat_mini_openid", wechat_openid = "staff-openid",
                valid = 1, expire_date = DateTime.Now.AddHours(1) });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "job-session");
            Assert.Equal(10, Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value).member_id);
            Assert.Equal(2, await db.member.CountAsync());
        }

        [Fact]
        public async Task 雪票结算复用同一微信其他有效会话的会员()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.miniSession.AddRange(
                new MiniSession { session_key = "peer-session", session_type = "wechat_mini_openid", wechat_openid = "peer-open", member_id = 11, valid = 1, expire_date = DateTime.Now.AddHours(1) },
                new MiniSession { session_key = "new-peer", session_type = "wechat_mini_openid", wechat_openid = "peer-open", valid = 1, expire_date = DateTime.Now.AddHours(1) });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "new-peer");
            Assert.Equal(11, Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value).member_id);
            Assert.Equal(2, await db.member.CountAsync());
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task 合并来源的旧微信关联不阻止新会员购买雪票(bool sessionPointsToMerged)
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.member.Add(new Member { id = 20, valid = 1, is_merge = 1, merge_id = 11, real_name = "", gender = "" });
            db.memberSocialAccount.AddRange(
                new MemberSocialAccount { member_id = 20, type = "wechat_mini_openid", num = "merged-open", valid = 0 },
                new MemberSocialAccount { member_id = 20, type = "wechat_unionid", num = "merged-union", valid = 0 });
            db.socialAccountForJob.Add(new SocialAccountForJob { wechat_mini_openid = "merged-open", member_id = 99999 });
            db.miniSession.Add(new MiniSession { session_key = "merged-session", session_type = "wechat_mini_openid", wechat_openid = "merged-open",
                wechat_unionid = "merged-union", member_id = sessionPointsToMerged ? 20 : null, valid = 1, expire_date = DateTime.Now.AddHours(1) });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, "merged-session");
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>(result.Result).Value);
            Assert.NotNull(order.member_id);
            Assert.NotEqual(20, order.member_id);
            Assert.NotEqual(11, order.member_id);
            Assert.Equal(order.member_id, (await db.miniSession.AsNoTracking().SingleAsync(s => s.session_key == "merged-session")).member_id);
            Assert.Equal(2, await db.memberSocialAccount.AsNoTracking().CountAsync(a => a.member_id == order.member_id && a.valid == 1));
            Assert.Equal(2, await db.memberSocialAccount.AsNoTracking().CountAsync(a => a.member_id == 20 && a.valid == 0));
        }

        [Fact]
        public async Task 雪票结算拒绝过期会话和有冲突的微信会员()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.miniSession.AddRange(
                new MiniSession { session_key = "expired", session_type = "wechat_mini_openid", wechat_openid = "expired-id", valid = 1, expire_date = DateTime.Now.AddMinutes(-1) },
                new MiniSession { session_key = "conflict", session_type = "wechat_mini_openid", wechat_openid = "conflict-open", wechat_unionid = "conflict-union", valid = 1, expire_date = DateTime.Now.AddHours(1) });
            db.memberSocialAccount.AddRange(
                new MemberSocialAccount { member_id = 10, type = "wechat_mini_openid", num = "conflict-open", valid = 1 },
                new MemberSocialAccount { member_id = 11, type = "wechat_unionid", num = "conflict-union", valid = 1 });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            foreach (var key in new[] { "expired", "conflict" })
            {
                var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = new() { Item(901, "13501177897") } }, key);
                Assert.IsType<BadRequestObjectResult>(result.Result);
            }
            Assert.Equal(2, await db.member.CountAsync());
            Assert.Empty(await db.order.ToListAsync());
        }

        [Fact]
        public async Task 取票状态与首次推荐绑定共同提交_写推荐失败时可下次重试()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.order.Add(new Order { id = 921, member_id = 11, staff_id = 28, type = "雪票", valid = 1 });
            db.skiPass.Add(new SkiPass { id = 922, order_id = 921, member_id = 11, resort = "万龙", valid = 1, is_used = 0 });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            var method = typeof(SkiPassController).GetMethod("CommitPickupAndReferralAsync");
            Assert.NotNull(method);
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_referral BEFORE INSERT ON biz_referee BEGIN SELECT RAISE(ABORT, 'test-failure'); END");
            var pass = await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 922);
            await Assert.ThrowsAnyAsync<Exception>(() => (Task)method!.Invoke(f.Controller(db), new object[] { pass })!);
            db.ChangeTracker.Clear();
            Assert.Equal(0, (await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 922)).is_used);
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_referral");
            await (Task)method!.Invoke(f.Controller(db), new object[] { pass })!;
            db.ChangeTracker.Clear();
            Assert.Equal(1, (await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 922)).is_used);
            Assert.Equal(28, (await db.bizReferee.AsNoTracking().SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        [Theory]
        [InlineData(null)]
        [InlineData(28)]
        public async Task 离职员工推荐关系保留_新雪票订单不创建分账(int? requestedStaff)
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            await db.staff.Where(s => s.id == 28).ExecuteUpdateAsync(x => x.SetProperty(s => s.valid, 0));
            db.bizReferee.Add(new BizReferee { member_id = 11, biz_type = "雪票", staff_id = 28, valid = true });
            db.orderShareRelation.Add(new OrderShareRelation { id = 201, staff_id = 28, type = "个人", name = "离职员工", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { staffId = requestedStaff, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(28, (await check.order.SingleAsync(o => o.id == order.id)).staff_id);
            Assert.False(await check.orderShare.AnyAsync(s => s.order_id == order.id && s.valid));
            Assert.Equal(0, (await check.orderPayment.SingleAsync(p => p.order_id == order.id)).need_share);
            Assert.Equal(28, (await check.bizReferee.SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        [Fact]
        public async Task 原推荐员工离职_本单在职员工仍可获得分账()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            await db.staff.Where(s => s.id == 28).ExecuteUpdateAsync(x => x.SetProperty(s => s.valid, 0));
            db.bizReferee.Add(new BizReferee { member_id = 11, biz_type = "雪票", staff_id = 28, valid = true });
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "在职员工", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(29, (await check.order.SingleAsync(o => o.id == order.id)).staff_id);
            Assert.Equal(202, (await check.orderShare.SingleAsync(s => s.order_id == order.id && s.valid)).relation_id);
            Assert.Equal(28, (await check.bizReferee.SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        [Theory]
        [InlineData(29, 29, 202)]
        [InlineData(null, 28, 201)]
        public async Task 订票员工优先_缺省时使用已有推荐员工(int? requestedStaff, int expectedStaff, int expectedRelation)
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.bizReferee.Add(new BizReferee { member_id = 11, biz_type = "雪票", staff_id = 28, valid = true });
            db.orderShareRelation.AddRange(
                new OrderShareRelation { id = 201, staff_id = 28, type = "个人", name = "员工A", valid = true },
                new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { staffId = requestedStaff, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(expectedStaff, (await check.order.SingleAsync(o => o.id == order.id)).staff_id);
            var share = await check.orderShare.SingleAsync(s => s.order_id == order.id && s.valid);
            Assert.Equal(expectedRelation, share.relation_id); Assert.Equal(1, share.amount);
            await new OrderController(check, f.Config, f.Http).SetReferee(order.id, null);
            Assert.Equal(28, (await check.bizReferee.SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        [Fact]
        public async Task 首次扫码下单仅记录员工_取票后才建立推荐关系()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.False(await check.bizReferee.AnyAsync(r => r.member_id == 11 && r.valid));
            await new OrderController(check, f.Config, f.Http).SetReferee(order.id, 123);
            Assert.Equal(29, (await check.bizReferee.SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        // 2026-11-08 用户定：员工系统分账是「每张票 1 元」，不是每单 1 元。
        // 做法：每张票一条 1 元的 order_share（和原来「系统 1 元分账」的识别口径 amount==1 一致），合计 = 张数。
        [Fact]
        public async Task 员工系统分账_每张票1元_3张票生成3条1元分账_合计3元()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest
            {
                staffId = 29,
                items = new List<SkipassCartItem>
                {
                    Item(901, "13501177897", date: D0, count: 2),
                    Item(902, "13900139000", date: D1, count: 1)
                }
            };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "staff-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(3, await check.skiPass.CountAsync(s => s.order_id == order.id));
            var shares = await check.orderShare.Where(s => s.order_id == order.id && s.valid).ToListAsync();
            Assert.Equal(3, shares.Count);
            Assert.All(shares, s => { Assert.Equal(1, s.amount); Assert.Equal(202, s.relation_id); Assert.False(s.dealed); Assert.Null(s.share_method); });
            Assert.Equal(3, shares.Sum(s => s.amount));
            Assert.Equal(1, (await check.orderPayment.SingleAsync(p => p.order_id == order.id)).need_share);
        }

        // ---------------- 分销商（教练 / 机构）订票二维码 ----------------

        static async Task<Introducer> AddDistributor(ApplicationDBContext db, int memberId, int relationId, string type = "教练", int valid = 1, bool newMember = true)
        {
            if (newMember) db.member.Add(new Member { id = memberId, real_name = "分销商" + memberId, gender = "男" });
            db.orderShareRelation.Add(new OrderShareRelation { id = relationId, type = "个人", name = "分销商" + memberId, valid = true });
            var intro = new Introducer { member_id = memberId, type = type, name = "分销商" + memberId, relation_id = relationId, valid = valid };
            db.introducer.Add(intro);
            await db.SaveChangesAsync();
            db.ChangeTracker.Clear();
            return intro;
        }

        [Fact]
        public async Task 分销商码_每张票1元系统分账给分销商_订单记在分销商名下_不记员工()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var intro = await AddDistributor(db, 12, 301, "机构");
            var request = new SkipassCartRequest { introducerId = intro.id,
                items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2), Item(902, "13900139000", date: D1, count: 1) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            var shares = await check.orderShare.Where(s => s.order_id == order.id && s.valid).ToListAsync();
            Assert.Equal(3, shares.Count);
            Assert.All(shares, s => { Assert.Equal(1, s.amount); Assert.Equal(301, s.relation_id); Assert.False(s.dealed); Assert.Null(s.share_method); Assert.NotNull(s.skipass_id); });
            Assert.Equal(3, shares.Select(s => s.skipass_id).Distinct().Count());   // 一张票最多一条
            Assert.Null((await check.order.AsNoTracking().SingleAsync(o => o.id == order.id)).staff_id);
            Assert.Equal(1, (await check.orderPayment.SingleAsync(p => p.order_id == order.id)).need_share);
            var row = await check.distributorOrder.SingleAsync(o => o.order_id == order.id);
            Assert.Equal((intro.id, 11, "雪票码"), (row.introducer_id, row.member_id, row.source));
            // 下单本身不建顾客归属：要等取票成功
            Assert.Empty(await check.distributorCustomer.ToListAsync());
        }

        [Fact]
        public async Task KOL的分销商码和教练机构一样_每张票1元分账()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var intro = await AddDistributor(db, 12, 301, "KOL");
            var request = new SkipassCartRequest { introducerId = intro.id, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(2, await check.orderShare.CountAsync(s => s.order_id == order.id && s.valid && s.relation_id == 301 && s.amount == 1));
            Assert.Equal(intro.id, (await check.distributorOrder.SingleAsync(o => o.order_id == order.id)).introducer_id);
        }

        [Fact]
        public async Task 分销商码优先于顾客原来的员工推荐_本单不再回退到员工()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.bizReferee.Add(new BizReferee { member_id = 11, biz_type = "雪票", staff_id = 28, valid = true });
            db.orderShareRelation.Add(new OrderShareRelation { id = 201, staff_id = 28, type = "个人", name = "原推荐员工", valid = true });
            var intro = await AddDistributor(db, 12, 301);
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { introducerId = intro.id, staffId = 28, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(new[] { 301 }, await check.orderShare.Where(s => s.order_id == order.id).Select(s => s.relation_id).ToArrayAsync());
            Assert.Null((await check.order.AsNoTracking().SingleAsync(o => o.id == order.id)).staff_id);
        }

        [Theory]
        [InlineData("停用")]
        [InlineData("其他类型")]
        [InlineData("本人")]
        [InlineData("不存在")]
        public async Task 无效的分销商码照常下单_但不分账_不记归属(string kind)
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            int introducerId = 9999;
            if (kind == "停用") introducerId = (await AddDistributor(db, 12, 301, "教练", valid: 0)).id;
            if (kind == "其他类型") introducerId = (await AddDistributor(db, 12, 301, "其他类型")).id;
            if (kind == "本人") introducerId = (await AddDistributor(db, 11, 301, "教练", newMember: false)).id;   // 顾客 11 自己就是这位分销商
            var request = new SkipassCartRequest { introducerId = introducerId, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(1, await check.skiPass.CountAsync(s => s.order_id == order.id));
            Assert.Empty(await check.orderShare.Where(s => s.order_id == order.id).ToListAsync());
            Assert.Empty(await check.distributorOrder.ToListAsync());
            Assert.Equal(0, (await check.orderPayment.SingleAsync(p => p.order_id == order.id)).need_share);
        }

        [Fact]
        public async Task 分销商码订单取票成功后建立顾客归属_先到先得_已有归属不变但订单仍记在当前分销商名下()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var first = await AddDistributor(db, 12, 301, "教练");
            var second = await AddDistributor(db, 13, 302, "机构");
            var method = typeof(SkiPassController).GetMethod("CommitPickupAndReferralAsync");
            async Task<int> BuyAndPick(int introducerId)
            {
                var request = new SkipassCartRequest { introducerId = introducerId, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
                var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
                // 取票用一个新的上下文：下单的上下文里这张票已被跟踪
                await using var pick = f.NewContext();
                var pass = await pick.skiPass.AsNoTracking().FirstAsync(s => s.order_id == order.id);
                await (Task)method!.Invoke(f.Controller(pick), new object[] { pass })!;
                return order.id;
            }
            int o1 = await BuyAndPick(first.id);
            await using var check = f.NewContext();
            var rel = await check.distributorCustomer.AsNoTracking().SingleAsync(c => c.member_id == 11 && c.valid == 1);
            Assert.Equal((first.id, "雪票码", o1.ToString()), (rel.introducer_id, rel.source, rel.source_ref));

            int o2 = await BuyAndPick(second.id);
            rel = await check.distributorCustomer.AsNoTracking().SingleAsync(c => c.member_id == 11 && c.valid == 1);
            Assert.Equal(first.id, rel.introducer_id);                       // 关系不变
            Assert.Equal(second.id, (await check.distributorOrder.AsNoTracking().SingleAsync(o => o.order_id == o2)).introducer_id);   // 这一单记在第二位名下
            Assert.Equal(2, await check.distributorOrder.AsNoTracking().CountAsync());
        }

        // ---- 归属记录是附带的：新表没建（部署顺序错了）或写入失败，都不能影响取票和下单 ----

        [Fact]
        public async Task 取票时分销商归属表不存在也能取票_员工推荐照常建立()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.order.Add(new Order { id = 951, member_id = 11, staff_id = 28, type = "雪票", valid = 1 });
            db.skiPass.Add(new SkiPass { id = 952, order_id = 951, member_id = 11, resort = "万龙", valid = 1, is_used = 0 });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync("DROP TABLE distributor_order");
            await db.Database.ExecuteSqlRawAsync("DROP TABLE distributor_customer");
            var method = typeof(SkiPassController).GetMethod("CommitPickupAndReferralAsync");
            var pass = await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 952);
            await (Task)method!.Invoke(f.Controller(db), new object[] { pass })!;       // 以前这里会抛异常、取票回滚
            db.ChangeTracker.Clear();
            Assert.Equal(1, (await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 952)).is_used);
            Assert.Equal(28, (await db.bizReferee.AsNoTracking().SingleAsync(r => r.member_id == 11 && r.valid)).staff_id);
        }

        [Fact]
        public async Task 取票时归属写入失败也能取票_不留半条归属()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var intro = await AddDistributor(db, 12, 301);
            db.order.Add(new Order { id = 961, member_id = 11, type = "雪票", valid = 1 });
            db.skiPass.Add(new SkiPass { id = 962, order_id = 961, member_id = 11, resort = "万龙", valid = 1, is_used = 0 });
            db.distributorOrder.Add(new DistributorOrder { order_id = 961, introducer_id = intro.id, member_id = 11, source = "雪票码" });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await db.Database.ExecuteSqlRawAsync("CREATE TRIGGER fail_customer BEFORE INSERT ON distributor_customer BEGIN SELECT RAISE(ABORT, 'test-failure'); END");
            var method = typeof(SkiPassController).GetMethod("CommitPickupAndReferralAsync");
            var pass = await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 962);
            await (Task)method!.Invoke(f.Controller(db), new object[] { pass })!;
            db.ChangeTracker.Clear();
            Assert.Equal(1, (await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 962)).is_used);
            Assert.Empty(await db.distributorCustomer.AsNoTracking().ToListAsync());
            // 表恢复正常后，下一次取票（同一顾客的另一张）照常建立归属
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER fail_customer");
            db.order.Add(new Order { id = 971, member_id = 11, type = "雪票", valid = 1 });
            db.skiPass.Add(new SkiPass { id = 972, order_id = 971, member_id = 11, resort = "万龙", valid = 1, is_used = 0 });
            db.distributorOrder.Add(new DistributorOrder { order_id = 971, introducer_id = intro.id, member_id = 11, source = "雪票码" });
            await db.SaveChangesAsync(); db.ChangeTracker.Clear();
            await (Task)method!.Invoke(f.Controller(db), new object[] { await db.skiPass.AsNoTracking().SingleAsync(s => s.id == 972) })!;
            db.ChangeTracker.Clear();
            Assert.Equal(intro.id, (await db.distributorCustomer.AsNoTracking().SingleAsync(c => c.member_id == 11)).introducer_id);
        }

        [Fact]
        public async Task 下单时订单归属表不存在也能下单_分账照常生成()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var intro = await AddDistributor(db, 12, 301);
            await db.Database.ExecuteSqlRawAsync("DROP TABLE distributor_order");
            var request = new SkipassCartRequest { introducerId = intro.id, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(2, await check.skiPass.CountAsync(s => s.order_id == order.id));
            Assert.Equal(2, await check.orderShare.CountAsync(s => s.order_id == order.id && s.valid && s.relation_id == 301 && s.amount == 1));
        }

        [Fact]
        public async Task 员工系统分账_每条分账记到自己那张票上_一张票最多一条()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest
            {
                staffId = 29,
                items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2), Item(902, "13900139000", date: D1, count: 1) }
            };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "staff-session")).Result).Value);
            await using var check = f.NewContext();
            var ticketIds = await check.skiPass.Where(s => s.order_id == order.id).Select(s => s.id).OrderBy(i => i).ToListAsync();
            var linked = await check.orderShare.Where(s => s.order_id == order.id && s.valid).Select(s => s.skipass_id).ToListAsync();
            Assert.Equal(3, ticketIds.Count);
            Assert.Equal(ticketIds.Cast<int?>(), linked.OrderBy(i => i));
        }

        [Fact]
        public async Task 员工系统分账_旧接口买2张也是2元()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.Equal(2, await check.orderShare.CountAsync(s => s.order_id == order.id && s.valid && s.amount == 1));
        }

        [Fact]
        public async Task 员工系统分账_付款成功后每张票一条1元分账记录_取票提交时整单全部选中()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            var request = new SkipassCartRequest
            {
                staffId = 29,
                items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2), Item(902, "13900139000", date: D1) }
            };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "staff-session")).Result).Value);
            await db.orderPayment.Where(p => p.order_id == order.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.status, "支付成功"));

            await using var pay = f.NewContext();
            var helper = new OrderShareController(pay, f.Config, f.Http);
            foreach (var share in await pay.orderShare.AsNoTracking().Where(s => s.valid && s.order_id == order.id).ToListAsync())
                await helper.CreatePaymentShare(share);

            await using var check = f.NewContext();
            var paymentShares = await check.paymentShare.AsNoTracking().Where(p => p.valid && p.orderShare.order_id == order.id).ToListAsync();
            Assert.Equal(3, paymentShares.Count);
            Assert.All(paymentShares, p => Assert.Equal(1, p.amount));
            var selected = await new OrderShareController(check, f.Config, f.Http).GetSystemTicketSharesAsync(order.id);
            Assert.Equal(3, selected.Count);
            Assert.Equal(3, selected.Sum(p => p.amount));
        }

        // ---------------- 雪票分账记录（后台「大好河山雪票」页的卡片）：分给谁、成没成、计划何时、何时成功 ----------------

        async Task<Order> 下单并付款_员工29有分账关系(Fixture f, int tickets, string? staffName = "张小飞")
        {
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.SaveChangesAsync();
            if (staffName != null) await db.Set<Staff>().Where(s => s.id == 29).ExecuteUpdateAsync(x => x.SetProperty(s => s.name, staffName));
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: tickets) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await db.orderPayment.Where(p => p.order_id == order.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.status, "支付成功"));
            await using var pay = f.NewContext();
            var helper = new OrderShareController(pay, f.Config, f.Http);
            foreach (var share in await pay.orderShare.AsNoTracking().Where(s => s.valid && s.order_id == order.id).ToListAsync())
                await helper.CreatePaymentShare(share);
            return order;
        }

        static SkipassShareRecordResult 取记录(ApiResult<object> r) => Assert.IsType<SkipassShareRecordResult>(r.data);

        static async Task<List<int>> 票号(Fixture f, int orderId)
        {
            await using var db = f.NewContext();
            return await db.skiPass.AsNoTracking().Where(s => s.order_id == orderId).Select(s => s.id).OrderBy(i => i).ToListAsync();
        }

        [Fact]
        public async Task 雪票分账记录_每张票只看到自己那一笔_已分账_被拒绝_待分账()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 3);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            var t1 = new DateTime(2026, 11, 7, 17, 41, 55); var t2 = new DateTime(2026, 11, 7, 17, 41, 56);
            async Task<PaymentShare> 这张票的分账(int ticketId) => await db.paymentShare.AsNoTracking().SingleAsync(p => p.orderShare.skipass_id == ticketId);
            var ok = await 这张票的分账(tickets[0]); var rejected = await 这张票的分账(tickets[1]);
            await db.paymentShare.Where(p => p.id == ok.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.success, (bool?)true)
                .SetProperty(p => p.submit_time, (DateTime?)t1).SetProperty(p => p.response_time, (DateTime?)t2).SetProperty(p => p.response_content, "30002003422026110728241824903"));
            await db.paymentShare.Where(p => p.id == rejected.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.success, (bool?)null)
                .SetProperty(p => p.submit_time, (DateTime?)t1).SetProperty(p => p.response_time, (DateTime?)t2).SetProperty(p => p.response_content, "INVALID_REQUEST:分账金额超出最大分账比例"));
            await db.skiPass.Where(s => s.id == tickets[0] || s.id == tickets[1]).ExecuteUpdateAsync(x => x.SetProperty(s => s.is_used, 1));

            var ctl = new SkipassShareRecordController(db);
            var r1 = 取记录(await ctl.GetBySkipass("staff-session", tickets[0]));
            Assert.Equal(tickets[0], r1.skipassId); Assert.True(r1.pickedUp); Assert.Null(r1.emptyReason);
            Assert.Equal("张小飞", r1.record!.receiver); Assert.Equal(1, r1.record.amount);
            Assert.Equal("已分账", r1.record.state); Assert.Equal("2026-11-07 17:41:56", r1.record.successTime); Assert.Equal("2026-11-07 17:41:55", r1.record.submitTime);
            var r2 = 取记录(await ctl.GetBySkipass("staff-session", tickets[1]));
            Assert.True(r2.pickedUp);
            Assert.Equal("被拒绝", r2.record!.state); Assert.Null(r2.record.successTime); Assert.Contains("超出最大分账比例", r2.record.memo);
            var r3 = 取记录(await ctl.GetBySkipass("staff-session", tickets[2]));
            Assert.False(r3.pickedUp);
            Assert.Equal("待分账", r3.record!.state); Assert.Null(r3.record.successTime); Assert.Null(r3.record.submitTime);
            Assert.Contains("取票后自动分账", r3.record.plan);
            Assert.Equal(3, new[] { r1, r2, r3 }.Select(r => r.record!.orderShareId).Distinct().Count());
        }

        [Fact]
        public async Task 雪票分账记录_提交了还没回执_显示处理中()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            await db.paymentShare.Where(p => p.orderShare.order_id == order.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.submit_time, (DateTime?)DateTime.Now));
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Equal("处理中", result.record!.state);
        }

        [Fact]
        public async Task 雪票分账记录_员工姓名为空时用收款方名称()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1, staffName: null);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Equal("员工B", result.record!.receiver);
        }

        [Fact]
        public async Task 雪票分账记录_介绍人分账和作废的分账不算这张票的分账()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 2);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            var mine = await db.orderShare.AsNoTracking().SingleAsync(s => s.skipass_id == tickets[0]);
            db.orderShare.Add(new OrderShare { order_id = order.id, relation_id = 202, amount = 20, valid = true, share_method = "manual", create_date = DateTime.Now });
            // 金额恰好是 1、又误写了票号的介绍人手动分账：靠「没有 share_method」把它和系统分账分开
            db.orderShare.Add(new OrderShare { order_id = order.id, relation_id = 202, amount = 1, valid = true, share_method = "manual", skipass_id = tickets[1], create_date = DateTime.Now });
            await db.SaveChangesAsync();
            await db.orderShare.Where(s => s.skipass_id == tickets[1] && s.share_method == null).ExecuteUpdateAsync(x => x.SetProperty(s => s.valid, false));
            var ctl = new SkipassShareRecordController(db);
            Assert.Equal(mine.id, 取记录(await ctl.GetBySkipass("staff-session", tickets[0])).record!.orderShareId);
            var second = 取记录(await ctl.GetBySkipass("staff-session", tickets[1]));
            Assert.Null(second.record);
            Assert.Contains("没有分账", second.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_没有记录推荐员工_说明原因()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var request = new SkipassCartRequest { items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            var tickets = await 票号(f, order.id);
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.record);
            Assert.Contains("没有记录推荐员工", result.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_推荐员工已离职_说明不产生分账()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            db.orderShareRelation.Add(new OrderShareRelation { id = 202, staff_id = 29, type = "个人", name = "员工B", valid = true });
            await db.Set<Staff>().Where(s => s.id == 29).ExecuteUpdateAsync(x => x.SetProperty(s => s.valid, 0).SetProperty(s => s.name, "张小飞"));
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            var tickets = await 票号(f, order.id);
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.record);
            Assert.Contains("张小飞", result.emptyReason);
            Assert.Contains("已离职", result.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_推荐员工没有分账关系_说明不产生分账()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            var tickets = await 票号(f, order.id);
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.record);
            Assert.Contains("没有分账收款账号", result.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_订单有分账但这张票没有_说明这张票没有分账()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 3);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            // 模拟旧规则：整单只有 1 条分账，挂在第一张票上
            await db.orderShare.Where(s => s.order_id == order.id && s.skipass_id != tickets[0]).ExecuteDeleteAsync();
            var ctl = new SkipassShareRecordController(db);
            Assert.NotNull(取记录(await ctl.GetBySkipass("staff-session", tickets[0])).record);
            var extra = 取记录(await ctl.GetBySkipass("staff-session", tickets[2]));
            Assert.Null(extra.record);
            Assert.Contains("这张票没有分账", extra.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_旧订单的分账没有记到票上_说明而不是误导()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 2);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            await db.orderShare.Where(s => s.order_id == order.id).ExecuteUpdateAsync(x => x.SetProperty(s => s.skipass_id, (int?)null));
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.record);
            Assert.Contains("没有记到具体的票", result.emptyReason);
        }

        [Fact]
        public async Task 雪票分账记录_只有店长以上能看_不是雪票订单上的票或不存在的票拒绝()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            db.order.Add(new Order { id = 99001, code = "ZL-1", type = "租赁", valid = 1 });
            db.skiPass.Add(new Models.SkiPass { id = 88001, order_id = 99001, member_id = 11, resort = "万龙", product_name = "x", count = 1 });
            await db.SaveChangesAsync();
            var ctl = new SkipassShareRecordController(db);
            Assert.Equal(2, (await ctl.GetBySkipass("no-such-session", tickets[0])).code);
            Assert.Equal(3, (await ctl.GetBySkipass("customer-session", tickets[0])).code);
            Assert.Equal(1, (await ctl.GetBySkipass("staff-session", 88001)).code);
            Assert.Equal(1, (await ctl.GetBySkipass("staff-session", 123456)).code);
        }

        [Fact]
        public async Task 取票后分账_只选这张票自己的那1元_旧的没挂票的分账仍随任何一张票分_不传票号时整单都选()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 3);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            var helper = new OrderShareController(db, f.Config, f.Http);
            async Task<List<int>> 选中的票(int? ticketId)
            {
                var rows = ticketId == null ? await helper.GetSystemTicketSharesAsync(order.id) : await helper.GetSystemTicketSharesOfTicketAsync(order.id, ticketId.Value);
                var ids = rows.Select(r => r.share_id).ToList();
                return await db.orderShare.AsNoTracking().Where(s => ids.Contains(s.id)).Select(s => s.skipass_id ?? 0).OrderBy(i => i).ToListAsync();
            }
            Assert.Equal(new[] { tickets[1] }, await 选中的票(tickets[1]));
            Assert.Equal(tickets, await 选中的票(null));

            // 这张票的分账已提交过：不再选中；别的票不受影响
            await db.paymentShare.Where(p => p.orderShare.skipass_id == tickets[1]).ExecuteUpdateAsync(x => x.SetProperty(p => p.submit_time, (DateTime?)DateTime.Now));
            Assert.Empty(await 选中的票(tickets[1]));
            Assert.Equal(new[] { tickets[0], tickets[2] }, await 选中的票(null));

            // 旧订单没挂票的分账：随任何一张票的取票一起分
            await db.orderShare.Where(s => s.skipass_id == tickets[0]).ExecuteUpdateAsync(x => x.SetProperty(s => s.skipass_id, (int?)null));
            Assert.Equal(new[] { 0, tickets[2] }, await 选中的票(tickets[2]));
        }

        [Fact]
        public async Task 员工系统分账_没有分账关系的员工不生成分账()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var request = new SkipassCartRequest { staffId = 29, items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2) } };
            var order = Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result).Value);
            await using var check = f.NewContext();
            Assert.False(await check.orderShare.AnyAsync(s => s.order_id == order.id));
            Assert.Equal(0, (await check.orderPayment.SingleAsync(p => p.order_id == order.id)).need_share);
        }

        [Fact]
        public async Task 购物车下单_一个订单一笔付款_每张票一条记录_总额是各张价格之和()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var request = new SkipassCartRequest
            {
                staffId = 28,
                items = new List<SkipassCartItem>
                {
                    Item(901, "13501177897", date: D0, count: 2),
                    Item(902, "13900139000", date: D1, count: 1)
                }
            };
            var result = await f.Controller(db).ReserveSkiPassCart(request, "staff-session");
            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var order = Assert.IsType<Order>(ok.Value);

            await using var check = f.NewContext();
            var orders = await check.order.Where(o => o.type == "雪票").ToListAsync();
            Assert.Single(orders);
            Assert.Equal(579 * 2 + 399, orders[0].total_amount);
            Assert.Equal(579 * 2 + 399, orders[0].paying_amount);
            var payments = await check.orderPayment.Where(p => p.order_id == order.id).ToListAsync();
            Assert.Single(payments);
            Assert.Equal(579 * 2 + 399, payments[0].amount);
            var passes = await check.skiPass.Where(s => s.order_id == order.id).OrderBy(s => s.id).ToListAsync();
            Assert.Equal(3, passes.Count);
            Assert.All(passes, p => Assert.Equal(1, p.count));
            Assert.Equal(new double?[] { 579, 579, 399 }, passes.Select(p => p.deal_price).ToArray());
            Assert.Equal(new[] { "13501177897", "13501177897", "13900139000" }, passes.Select(p => p.contact_cell).ToArray());
            Assert.All(passes, p => Assert.Equal(0, p.valid)); // 付款成功后才生效
        }

        [Fact]
        public async Task 旧接口买2张_按张数展开成2条记录_订单金额是2倍单价_不再乘两次()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var result = await f.Controller(db).ReserveSkiPass(901, D0, 2, "13501177897", "张三", "staff-session");
            Assert.IsType<OkObjectResult>(result.Result);
            await using var check = f.NewContext();
            var order = await check.order.SingleAsync(o => o.type == "雪票");
            Assert.Equal(579 * 2, order.total_amount);
            Assert.Equal(2, await check.skiPass.CountAsync(s => s.order_id == order.id));
        }

        [Theory]
        [InlineData("empty")]
        [InlineData("badCell")]
        [InlineData("tooMany")]
        [InlineData("noPrice")]
        [InlineData("noProduct")]
        public async Task 购物车下单_非法请求被拒绝_不建订单(string kind)
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var items = kind switch
            {
                "empty" => new List<SkipassCartItem>(),
                "badCell" => new List<SkipassCartItem> { Item(901, "123", date: D0) },
                "tooMany" => new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 11) },
                "noPrice" => new List<SkipassCartItem> { Item(901, "13501177897", date: DateTime.Today.AddDays(40)) },
                _ => new List<SkipassCartItem> { Item(99999, "13501177897", date: D0) }
            };
            var result = await f.Controller(db).ReserveSkiPassCart(new SkipassCartRequest { items = items }, "staff-session");
            Assert.IsType<BadRequestObjectResult>(result.Result);
            await using var check = f.NewContext();
            Assert.Empty(await check.order.ToListAsync());
            Assert.Empty(await check.skiPass.ToListAsync());
        }

        [Fact]
        public async Task 购物车下单_顾客会话也能订_订单属于顾客()
        {
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var result = await f.Controller(db).ReserveSkiPassCart(
                new SkipassCartRequest { items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } }, "customer-session");
            var ok = Assert.IsType<OkObjectResult>(result.Result);
            var order = Assert.IsType<SnowmeetApi.Models.Order>(ok.Value);
            Assert.Equal(11, order.member_id);
            await using var check = f.NewContext();
            var pass = await check.skiPass.SingleAsync();
            Assert.Equal(11, pass.member_id);
        }

        [Fact]
        public async Task 购物车下单_预存款不够_顾客看到的提示不带账号名和预存款字样_店员看原提示()
        {
            await using var f = await Fixture.Create();
            f.Balances["万龙自我游"] = 100;
            await using var db = f.NewContext();
            var request = new SkipassCartRequest { items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };

            var customer = Assert.IsType<BadRequestObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result);
            string msg = (string)customer.Value!;
            Assert.DoesNotContain("预存款", msg);
            Assert.DoesNotContain("万龙自我游", msg);
            Assert.Contains("暂时不能订票", msg);

            var staff = Assert.IsType<BadRequestObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "staff-session")).Result);
            Assert.Contains("万龙自我游预存款不足", (string)staff.Value!);
            await using var check = f.NewContext();
            Assert.Empty(await check.order.ToListAsync());
        }

        [Fact]
        public async Task 购物车下单_查预存款失败_顾客看到的提示不带账号名和预存款字样()
        {
            await using var f = await Fixture.Create();
            f.BalanceFails = true;
            await using var db = f.NewContext();
            var request = new SkipassCartRequest { items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0) } };
            var customer = Assert.IsType<BadRequestObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "customer-session")).Result);
            string msg = (string)customer.Value!;
            Assert.DoesNotContain("预存款", msg);
            Assert.DoesNotContain("万龙自我游", msg);
            var staff = Assert.IsType<BadRequestObjectResult>((await f.Controller(db).ReserveSkiPassCart(request, "staff-session")).Result);
            Assert.Contains("预存款失败", (string)staff.Value!);
        }

        // ---------------- 下单预警：大好河山预存款低于 2000 时给苍杰、布乖发企业微信（2026-11-18） ----------------

        sealed class AlertRecorder
        {
            public readonly List<(string text, string to)> Sent = new();
            public bool Throw;
            public Task<bool> Send(string text, string to)
            {
                Sent.Add((text, to));
                if (Throw) throw new InvalidOperationException("企业微信接口不可用");
                return Task.FromResult(true);
            }
        }

        static SupplierBalanceAlertService NewAlerts(AlertRecorder rec) =>
            new(rec.Send, () => DateTime.Now, () => "Snowmeet-CangJie_1|Snowmeet-Buguai");

        static SkipassCartRequest 一张票(int productId) =>
            new() { items = new List<SkipassCartItem> { Item(productId, "13501177897", date: D0) } };

        [Fact]
        public async Task 下单预警_大好河山余额低于2000_发给两个人_订单照常下()
        {
            await using var f = await Fixture.Create();
            f.Balances["大好河山"] = 1500;   // 票价 399，付得起，但低于 2000
            await using var db = f.NewContext();
            var rec = new AlertRecorder();
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result).Value);
            await alerts.WhenIdleAsync();
            var sent = Assert.Single(rec.Sent);
            Assert.Equal("Snowmeet-CangJie_1|Snowmeet-Buguai", sent.to);
            Assert.Contains("大好河山", sent.text);
            Assert.Contains("1500.00", sent.text);
        }

        [Fact]
        public async Task 下单预警_余额低到付不起这张票_订单被拒绝但预警照发()
        {
            await using var f = await Fixture.Create();
            f.Balances["大好河山"] = 100;    // 票价 399，不够
            await using var db = f.NewContext();
            var rec = new AlertRecorder();
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            Assert.IsType<BadRequestObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result);
            await alerts.WhenIdleAsync();
            Assert.Contains("100.00", Assert.Single(rec.Sent).text);
        }

        [Fact]
        public async Task 下单预警_大好河山余额够_或是别的账号余额低_都不发()
        {
            await using var f = await Fixture.Create();
            f.Balances["大好河山"] = 2500;
            f.Balances["万龙自我游"] = 700;    // 万龙自我游低于 2000 也不预警（用户只要大好河山）
            await using var db = f.NewContext();
            var rec = new AlertRecorder();
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            Assert.IsType<OkObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result);
            Assert.IsType<OkObjectResult>((await ctl.ReserveSkiPassCart(一张票(901), "customer-session")).Result);   // 579 付得起 700
            await alerts.WhenIdleAsync();
            Assert.Empty(rec.Sent);
        }

        [Fact]
        public async Task 下单预警_查余额失败不预警_查不到不等于没钱()
        {
            await using var f = await Fixture.Create();
            f.BalanceFails = true;
            await using var db = f.NewContext();
            var rec = new AlertRecorder();
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            Assert.IsType<BadRequestObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result);
            await alerts.WhenIdleAsync();
            Assert.Empty(rec.Sent);
        }

        [Fact]
        public async Task 下单预警_企业微信发不出去也不影响下单()
        {
            await using var f = await Fixture.Create();
            f.Balances["大好河山"] = 1500;
            await using var db = f.NewContext();
            var rec = new AlertRecorder { Throw = true };
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result).Value);
            await alerts.WhenIdleAsync();
            Assert.Single(rec.Sent);
        }

        [Fact]
        public async Task 下单预警_没有配置预警服务时订单照常下_不抛异常()
        {
            await using var f = await Fixture.Create();
            f.Balances["大好河山"] = 1500;
            await using var db = f.NewContext();
            var ctl = f.Controller(db);   // 没设 BalanceAlerts，也没有全局共用的：什么都不发
            Assert.IsType<Order>(Assert.IsType<OkObjectResult>((await ctl.ReserveSkiPassCart(一张票(902), "customer-session")).Result).Value);
        }

        [Fact]
        public async Task 出票时查到的余额也走同一个预警入口()
        {
            // 付款后出票（AutoReserveOnce）会再查一次余额，用的就是这个入口；出票本身要请求供应商，这里直接测入口
            await using var f = await Fixture.Create();
            await using var db = f.NewContext();
            var rec = new AlertRecorder();
            var alerts = NewAlerts(rec);
            var ctl = f.Controller(db);
            ctl.BalanceAlerts = alerts;
            ctl.NoteSupplierBalance("大好河山", null);       // 没查到：不发
            ctl.NoteSupplierBalance("万龙自我游", 100);      // 不是大好河山：不发
            ctl.NoteSupplierBalance("大好河山", 5000);       // 够：不发
            await alerts.WhenIdleAsync();
            Assert.Empty(rec.Sent);
            ctl.NoteSupplierBalance("大好河山", 1200);
            await alerts.WhenIdleAsync();
            Assert.Contains("1200.00", Assert.Single(rec.Sent).text);
        }

        [Fact]
        public async Task 购物车下单_某个自我游账号预存款不够_整单不让订()
        {
            await using var f = await Fixture.Create();
            f.Balances["万龙自我游"] = 1000;   // 901 要 579 ×2 = 1158，不够
            f.Balances["大好河山"] = 100000;
            await using var db = f.NewContext();
            var request = new SkipassCartRequest
            {
                items = new List<SkipassCartItem> { Item(901, "13501177897", date: D0, count: 2), Item(902, "13501177897", date: D0) }
            };
            var result = await f.Controller(db).ReserveSkiPassCart(request, "staff-session");
            var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Contains("万龙自我游预存款不足", (string)bad.Value!);
            await using var check = f.NewContext();
            Assert.Empty(await check.order.ToListAsync());
        }

        // ---------------- 票取消 → 这张票那 1 元分账也取消（2026-11-18 用户：票取消了，分账也应该是取消状态） ----------------

        // 给订单 900 的某张票挂一笔系统分账（1 元，没有 share_method）；submitted 为真表示已经提交给微信
        static async Task SeedTicketShare(Fixture f, int shareId, int ticketId, bool submitted = false, bool succeeded = false)
        {
            await using var db = f.NewContext();
            db.orderShare.Add(new OrderShare { id = shareId, order_id = 900, relation_id = 202, amount = 1, valid = true, skipass_id = ticketId, create_date = DateTime.Now });
            db.paymentShare.Add(new PaymentShare { id = shareId + 10, payment_id = 800, share_id = shareId, out_trade_no = "x_FZ_" + shareId, amount = 1, valid = true,
                submit_time = submitted || succeeded ? DateTime.Now : null, response_time = succeeded ? DateTime.Now : null, success = succeeded ? true : null });
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task 确认取消一张票_这张票没提交的1元分账作废_别的票和介绍人分账不动()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await SeedTicketShare(f, 701, 501); await SeedTicketShare(f, 702, 502); await SeedTicketShare(f, 703, 503);
            await using (var seed = f.NewContext())
            {
                seed.orderShare.Add(new OrderShare { id = 790, order_id = 900, relation_id = 202, amount = 20, valid = true, share_method = "auto", create_date = DateTime.Now });
                seed.paymentShare.Add(new PaymentShare { id = 800, payment_id = 800, share_id = 790, out_trade_no = "x_FZ_790", amount = 20, valid = true });
                await seed.SaveChangesAsync();
            }
            await using var db = f.NewContext();
            var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 502);
            pass.is_cancel = 1;
            await f.Controller(db).AutoRefundCancelled(pass, "退票确认退款", null);

            await using var check = f.NewContext();
            Assert.False((await check.orderShare.SingleAsync(s => s.id == 702)).valid);
            var voided = await check.paymentShare.SingleAsync(p => p.share_id == 702);
            Assert.False(voided.valid);
            Assert.Contains("票已取消", voided.memo);
            Assert.Null(voided.submit_time);
            foreach (int keep in new[] { 701, 703, 790 })
            {
                Assert.True((await check.orderShare.SingleAsync(s => s.id == keep)).valid);
                Assert.True((await check.paymentShare.SingleAsync(p => p.share_id == keep)).valid);
            }
        }

        [Fact]
        public async Task 出票失败的票_这张票的1元分账同样作废()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await SeedTicketShare(f, 701, 501); await SeedTicketShare(f, 703, 503);
            await using var db = f.NewContext();
            var failed = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 503);
            failed.is_cancel = -2;
            await f.Controller(db).AutoRefundFailedBooking(failed, "出票失败退款");

            await using var check = f.NewContext();
            Assert.False((await check.orderShare.SingleAsync(s => s.id == 703)).valid);
            Assert.False((await check.paymentShare.SingleAsync(p => p.share_id == 703)).valid);
            Assert.True((await check.orderShare.SingleAsync(s => s.id == 701)).valid);
        }

        [Fact]
        public async Task 已经提交给微信的分账不作废_处理中或已成功的不能当没发生过()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await SeedTicketShare(f, 701, 501, submitted: true);     // 处理中
            await SeedTicketShare(f, 702, 502, succeeded: true);     // 已分账
            await using var db = f.NewContext();
            foreach (int id in new[] { 501, 502 })
            {
                var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == id);
                pass.is_cancel = 1;
                await f.Controller(db).AutoRefundCancelled(pass, "退票确认退款", null);
            }
            await using var check = f.NewContext();
            Assert.True((await check.orderShare.SingleAsync(s => s.id == 701)).valid);
            Assert.True((await check.orderShare.SingleAsync(s => s.id == 702)).valid);
            Assert.True((await check.paymentShare.SingleAsync(p => p.share_id == 702)).valid);
        }

        [Theory]
        [InlineData(0)]    // 正常
        [InlineData(2)]    // 取消申请待供应商审核
        [InlineData(3)]    // 取消申请已提交
        [InlineData(-1)]   // 取消出错
        public async Task 还没确认取消的票_分账不动(int isCancel)
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await SeedTicketShare(f, 702, 502);
            await using var db = f.NewContext();
            var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 502);
            pass.is_cancel = isCancel;
            await f.Controller(db).AutoRefundCancelled(pass, "退票确认退款", null);
            await using var check = f.NewContext();
            Assert.True((await check.orderShare.SingleAsync(s => s.id == 702)).valid);
            Assert.True((await check.paymentShare.SingleAsync(p => p.share_id == 702)).valid);
        }

        [Fact]
        public async Task 重复处理同一张取消的票_不出错_分账还是作废的()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await SeedTicketShare(f, 702, 502);
            await using var db = f.NewContext();
            var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 502);
            pass.is_cancel = 1;
            var ctl = f.Controller(db);
            await ctl.AutoRefundCancelled(pass, "退票确认退款", null);
            await ctl.AutoRefundCancelled(pass, "退票确认退款", null);
            await using var check = f.NewContext();
            Assert.False((await check.orderShare.SingleAsync(s => s.id == 702)).valid);
            Assert.Single(await check.paymentShare.Where(p => p.share_id == 702).ToListAsync());
        }

        [Fact]
        public async Task 分账记录卡片_票已取消显示已取消_不再写取票后自动分账()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 2);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            // 票已确认取消，但分账还没来得及作废（比如存量数据）：卡片也要显示已取消
            await db.skiPass.Where(s => s.id == tickets[0]).ExecuteUpdateAsync(x => x.SetProperty(s => s.is_cancel, 1));
            var ctl = new SkipassShareRecordController(db);
            var cancelled = 取记录(await ctl.GetBySkipass("staff-session", tickets[0]));
            Assert.False(cancelled.pickedUp);
            Assert.True(cancelled.cancelled);                 // 小程序据此不再写「取票后自动分给推荐员工」
            Assert.Equal("已取消", cancelled.record!.state);
            Assert.Equal("张小飞", cancelled.record.receiver);
            Assert.Contains("不再分账", cancelled.record.plan);
            Assert.DoesNotContain("取票后自动分账", cancelled.record.plan);
            var other = 取记录(await ctl.GetBySkipass("staff-session", tickets[1]));
            Assert.False(other.cancelled);
            Assert.Equal("待分账", other.record!.state);     // 同订单另一张没取消的票不受影响
        }

        [Fact]
        public async Task 分账记录卡片_分账作废之后仍显示已取消_不是没有分账()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            await db.skiPass.Where(s => s.id == tickets[0]).ExecuteUpdateAsync(x => x.SetProperty(s => s.is_cancel, 1));
            var voided = await new SkipassShareCancelService(db).CancelPendingAsync(tickets[0]);
            Assert.Single(voided);
            Assert.Empty(await new SkipassShareCancelService(db).CancelPendingAsync(tickets[0]));   // 再来一次没有可作废的

            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.emptyReason);
            Assert.Equal("已取消", result.record!.state);
            Assert.Equal("张小飞", result.record.receiver);
        }

        [Fact]
        public async Task 分账记录卡片_票取消了但分账已经成功_按已分账显示()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            await db.paymentShare.Where(p => p.orderShare.order_id == order.id).ExecuteUpdateAsync(x => x.SetProperty(p => p.success, (bool?)true)
                .SetProperty(p => p.submit_time, (DateTime?)DateTime.Now).SetProperty(p => p.response_time, (DateTime?)DateTime.Now));
            await db.skiPass.Where(s => s.id == tickets[0]).ExecuteUpdateAsync(x => x.SetProperty(s => s.is_cancel, 1));
            Assert.Equal("已分账", 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0])).record!.state);
        }

        [Fact]
        public async Task 分账记录卡片_取消的票没有任何分账_说明是因为票已取消()
        {
            await using var f = await Fixture.Create();
            var order = await 下单并付款_员工29有分账关系(f, 1);
            var tickets = await 票号(f, order.id);
            await using var db = f.NewContext();
            await db.orderShare.Where(s => s.skipass_id == tickets[0]).ExecuteDeleteAsync();   // 没有分账记录的取消票
            await db.skiPass.Where(s => s.id == tickets[0]).ExecuteUpdateAsync(x => x.SetProperty(s => s.is_cancel, 1));
            var result = 取记录(await new SkipassShareRecordController(db).GetBySkipass("staff-session", tickets[0]));
            Assert.Null(result.record);
            Assert.True(result.cancelled);
            Assert.Contains("已取消", result.emptyReason);
        }

        // ---------------- 退款：按票退、写到对应的票 ----------------

        [Fact]
        public async Task 购物车订单取消一张_只退这一张的成交价_退款行记下票号()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下"); // 非微信/支付宝：退款只建记录，不发真实请求
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 502);
            pass.is_cancel = 1;
            await ctl.AutoRefundCancelled(pass, "退票确认退款", null);

            await using var check = f.NewContext();
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(399, refunds[0].amount);          // 这一张的成交价，不是整笔 1557
            Assert.Equal(502, refunds[0].skipass_id);
            Assert.Equal("系统自动退款", refunds[0].oper);
        }

        [Fact]
        public async Task 同一张票已经有退款行_不重复退_另一张票照常退()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                seed.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = 900, payment_id = 800, amount = 399, skipass_id = 502,
                    refund_id = "R1", state = 1, out_refund_no = "x_TK_01" });
                await seed.SaveChangesAsync();
            }
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            var same = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 502);
            same.is_cancel = 1;
            await ctl.AutoRefundCancelled(same, "退票确认退款", null);
            var other = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 501);
            other.is_cancel = 1;
            await ctl.AutoRefundCancelled(other, "退票确认退款", null);

            await using var check = f.NewContext();
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).OrderBy(r => r.id).ToListAsync();
            Assert.Equal(2, refunds.Count);
            Assert.Equal(new int?[] { 502, 501 }, refunds.Select(r => r.skipass_id).ToArray());
            Assert.Equal(579, refunds[1].amount);
        }

        [Fact]
        public async Task 累计退款不能超过支付额()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                // 之前已经退过 1200（比如手工退的），这张票 579 再退会超过 1557
                seed.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = 900, payment_id = 800, amount = 1200, refund_id = "R0",
                    state = 1, out_refund_no = "x_TK_01" });
                await seed.SaveChangesAsync();
            }
            await using var db = f.NewContext();
            var pass = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 501);
            pass.is_cancel = 1;
            await f.Controller(db).AutoRefundCancelled(pass, "退票确认退款", null);
            await using var check = f.NewContext();
            Assert.Equal(1, await check.orderPaymentRefund.CountAsync(r => r.order_id == 900));
        }

        [Fact]
        public async Task 预订失败的票_自动退这一张的款_已有供应商订单号的不退()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            var failed = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 503);
            failed.is_cancel = -2;
            await ctl.AutoRefundFailedBooking(failed, "出票失败退款");
            var withOrderNo = await db.skiPass.AsNoTracking().FirstAsync(s => s.id == 501);
            withOrderNo.is_cancel = -2;
            withOrderNo.reserve_no = "999";
            await ctl.AutoRefundFailedBooking(withOrderNo, "出票失败退款");

            await using var check = f.NewContext();
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(579, refunds[0].amount);
            Assert.Equal(503, refunds[0].skipass_id);
        }

        [Fact]
        public async Task 退款成功后续_记到被退的那张票_另几张票的赠券不被作废()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                seed.orderPaymentRefund.Add(new OrderPaymentRefund { id = 7001, order_id = 900, payment_id = 800, amount = 399, skipass_id = 502,
                    refund_id = "R1", state = 1, out_refund_no = "x_TK_01" });
                seed.ticket.Add(new Ticket { order_id = 900, used = 0, code = "T1", create_memo = "x" });
                var cancelled = await seed.skiPass.FirstAsync(s => s.id == 502);
                cancelled.is_cancel = 1;
                seed.skiPass.Update(cancelled); // 夹具的上下文不跟踪实体，要显式 Update 才会写库
                await seed.SaveChangesAsync();
            }
            await using (var db = f.NewContext())
            {
                await f.Controller(db).RefundCallBack(800, 7001);
            }
            await using var check = f.NewContext();
            Assert.Equal(399, (await check.skiPass.FirstAsync(s => s.id == 502)).refund_amount);
            Assert.Null((await check.skiPass.FirstAsync(s => s.id == 501)).refund_amount);
            Assert.Null((await check.skiPass.FirstAsync(s => s.id == 503)).refund_amount);
            // 另两张票还在持有：订单的赠券不取消
            Assert.NotEqual("订单取消", (await check.ticket.FirstAsync(t => t.code == "T1")).use_memo);
        }

        [Fact]
        public async Task 退款成功后续_这单最后一张票也处理完时才取消订单的赠券()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                seed.orderPaymentRefund.Add(new OrderPaymentRefund { id = 7001, order_id = 900, payment_id = 800, amount = 399, skipass_id = 502,
                    refund_id = "R1", state = 1, out_refund_no = "x_TK_01" });
                seed.ticket.Add(new Ticket { order_id = 900, used = 0, code = "T1", create_memo = "x" });
                foreach (int id in new[] { 501, 502, 503 })
                {
                    var p = await seed.skiPass.FirstAsync(s => s.id == id);
                    p.is_cancel = 1;
                    seed.skiPass.Update(p);
                }
                await seed.SaveChangesAsync();
            }
            await using (var db = f.NewContext())
            {
                await f.Controller(db).RefundCallBack(800, 7001);
            }
            await using var check = f.NewContext();
            Assert.Equal("订单取消", (await check.ticket.FirstAsync(t => t.code == "T1")).use_memo);
        }

        // ---------------- 出票中 / 出票失败 ----------------

        [Fact]
        public void 出票中怎么处理_90秒内等_30分钟内重试_之后确认失败()
        {
            var start = new DateTime(2026, 10, 31, 19, 0, 0);
            Assert.Equal(SkipassSaleRules.IssuingAction.Wait, SkipassSaleRules.DecideIssuing(start, start.AddSeconds(90)));
            Assert.Equal(SkipassSaleRules.IssuingAction.Retry, SkipassSaleRules.DecideIssuing(start, start.AddSeconds(91)));
            Assert.Equal(SkipassSaleRules.IssuingAction.Retry, SkipassSaleRules.DecideIssuing(start, start.AddMinutes(30)));
            Assert.Equal(SkipassSaleRules.IssuingAction.GiveUp, SkipassSaleRules.DecideIssuing(start, start.AddMinutes(30).AddSeconds(1)));
        }

        [Theory]
        [InlineData(null, 0, false)]     // 出票中（没有供应商订单号）：不能退
        [InlineData("", 0, false)]
        [InlineData("123", 0, true)]     // 已出票：可以走退票
        [InlineData(null, -2, true)]     // 确认出票失败：可以退款
        [InlineData(null, 1, false)]
        public void 出票中不允许退票退款(string? reserveNo, int isCancel, bool expect)
        {
            Assert.Equal(expect, SkipassSaleRules.CanRefundBeforeIssued(reserveNo, isCancel));
        }

        [Fact]
        public async Task 出票中的票_退票接口被拒绝_状态不变()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using var db = f.NewContext();
            var result = await f.Controller(db).Cancel(501, "staff-session");
            var bad = Assert.IsType<BadRequestObjectResult>(result.Result);
            Assert.Contains("出票中", (string)bad.Value!);
            await using var check = f.NewContext();
            var pass = await check.skiPass.FirstAsync(p => p.id == 501);
            Assert.Equal(0, pass.is_cancel);
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
        }

        [Fact]
        public async Task 出票中的票_手工退款接口被拒绝()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using var db = f.NewContext();
            var result = await f.Controller(db).Refund(501, "手工退款", "staff-session");
            Assert.IsType<BadRequestObjectResult>(result.Result);
            await using var check = f.NewContext();
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
        }

        [Fact]
        public async Task 后台出票检查_超过30分钟没出成_确认出票失败并自动退这一张的款_90秒内的不动()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                var old = await seed.skiPass.FirstAsync(p => p.id == 501);
                old.booking_now = true;
                old.update_date = DateTime.Now.AddMinutes(-31);
                seed.skiPass.Update(old);
                var fresh = await seed.skiPass.FirstAsync(p => p.id == 502);
                fresh.booking_now = true;
                fresh.update_date = DateTime.Now.AddSeconds(-20);
                seed.skiPass.Update(fresh);
                await seed.SaveChangesAsync();
            }
            await using (var db = f.NewContext())
            {
                await f.Controller(db).RefreshIssuing();
            }
            await using var check = f.NewContext();
            var timedOut = await check.skiPass.FirstAsync(p => p.id == 501);
            Assert.Equal(-2, timedOut.is_cancel);
            Assert.Contains("出票失败", timedOut.memo);
            Assert.Equal(0, (await check.skiPass.FirstAsync(p => p.id == 502)).is_cancel);
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(579, refunds[0].amount);       // 这一张的成交价，不是整笔 1557
            Assert.Equal(501, refunds[0].skipass_id);
        }

        [Fact]
        public async Task 后台出票检查_已经是出票失败还没退款的补退_退过的不重复()
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                foreach (int id in new[] { 502, 503 })
                {
                    var p = await seed.skiPass.FirstAsync(x => x.id == id);
                    p.is_cancel = -2;
                    seed.skiPass.Update(p);
                }
                seed.orderPaymentRefund.Add(new OrderPaymentRefund { order_id = 900, payment_id = 800, amount = 579, skipass_id = 503,
                    refund_id = "R1", state = 1, out_refund_no = "x_TK_01" });
                await seed.SaveChangesAsync();
            }
            await using (var db = f.NewContext())
            {
                await f.Controller(db).RefreshIssuing();
                await f.Controller(db).RefreshIssuing();
            }
            await using var check = f.NewContext();
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).OrderBy(r => r.id).ToListAsync();
            Assert.Equal(new int?[] { 503, 502 }, refunds.Select(r => r.skipass_id).ToArray());
            Assert.Equal(399, refunds[1].amount);
        }

        // ---------------- 取票二维码转发 ----------------

        [Theory]
        [InlineData("https://dimg04.c-ctrip.com/images/0450l12000ub6ustm1A2C.png", true)]
        [InlineData("https://www.zowoyoo.com/qr/abc.png", true)]
        [InlineData("https://zowoyoo.com/a.png", true)]
        [InlineData("http://www.zowoyoo.com/qr/abc.png", true)]
        [InlineData("http://img01.taobaocdn.com/bao/uploaded/i3/O1CN01kFI9QkstBLB0PAye_!!6000000004382-2-eticket.png", true)]
        [InlineData("https://img.alicdn.com/tfs/abc.png", true)]
        [InlineData("https://evil.com/zowoyoo.com/a.png", false)]
        [InlineData("https://zowoyoo.com.evil.com/a.png", false)]          // 后缀骗不了
        [InlineData("https://evilzowoyoo.com/a.png", false)]
        [InlineData("https://eviltaobaocdn.com/a.png", false)]
        [InlineData("http://127.0.0.1/a.png", false)]
        [InlineData("ftp://img01.taobaocdn.com/a.png", false)]
        [InlineData("file:///etc/passwd", false)]
        [InlineData("", false)]
        [InlineData(null, false)]
        public void 二维码图片只取供应商域名下的图片(string? url, bool expect)
        {
            Assert.Equal(expect, SkipassSaleRules.IsAllowedQrImageUrl(url));
        }

        static readonly byte[] PngBytes = new byte[] { 0x89, 0x50, 0x4E, 0x47, 1, 2, 3 };

        static async Task SeedQrPass(Fixture f, string? qrUrl, int memberId = 10)
        {
            await using var db = f.NewContext();
            db.skiPass.Add(new SnowmeetApi.Models.SkiPass { id = 601, order_id = 900, member_id = memberId, product_id = 901, resort = "万龙",
                product_name = "p", count = 1, deal_price = 579, valid = 1, qr_code_url = qrUrl, reserve_date = D0 });
            await db.SaveChangesAsync();
        }

        [Fact]
        public async Task 二维码转发_购买者本人拿到图片_按地址缓存只取一次()
        {
            await using var f = await Fixture.Create();
            await SeedQrPass(f, "https://dimg04.c-ctrip.com/images/cache-test-1.png");
            int fetches = 0;
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            ctl.QrFetcher = url => { fetches++; return Task.FromResult((PngBytes, "image/png")); };
            var first = Assert.IsType<FileContentResult>(await ctl.QrImage(601, "staff-session"));
            Assert.Equal("image/png", first.ContentType);
            Assert.Equal(PngBytes, first.FileContents);
            Assert.IsType<FileContentResult>(await ctl.QrImage(601, "staff-session"));
            Assert.Equal(1, fetches);
        }

        [Fact]
        public async Task 二维码转发_别人的票_顾客拿不到_在职店员可以()
        {
            await using var f = await Fixture.Create();
            await SeedQrPass(f, "https://dimg04.c-ctrip.com/images/cache-test-2.png", memberId: 11);
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            ctl.QrFetcher = url => Task.FromResult((PngBytes, "image/png"));
            // 票是顾客 11 的：店员 10 能看，另一个普通会话（这里用无效会话）不行
            Assert.IsType<FileContentResult>(await ctl.QrImage(601, "staff-session"));
            Assert.IsType<BadRequestResult>(await ctl.QrImage(601, "no-such-session"));
            Assert.IsType<BadRequestResult>(await ctl.QrImage(601, ""));
        }

        [Fact]
        public async Task 二维码转发_没有会话的顾客看别人的票被拒绝()
        {
            await using var f = await Fixture.Create();
            await SeedQrPass(f, "https://dimg04.c-ctrip.com/images/cache-test-3.png", memberId: 10); // 店员自己的票
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            ctl.QrFetcher = url => Task.FromResult((PngBytes, "image/png"));
            Assert.IsType<BadRequestResult>(await ctl.QrImage(601, "customer-session")); // 顾客 11 看店员 10 的票
        }

        [Fact]
        public async Task 二维码转发_没有二维码_不存在的票_非供应商域名_取图失败()
        {
            await using var f = await Fixture.Create();
            await SeedQrPass(f, null);
            await using var db = f.NewContext();
            var ctl = f.Controller(db);
            ctl.QrFetcher = url => Task.FromResult((PngBytes, "image/png"));
            Assert.IsType<NotFoundResult>(await ctl.QrImage(601, "staff-session"));
            Assert.IsType<NotFoundResult>(await ctl.QrImage(999, "staff-session"));

            await using var f2 = await Fixture.Create();
            await SeedQrPass(f2, "https://evil.example.com/a.png");
            await using var db2 = f2.NewContext();
            var ctl2 = f2.Controller(db2);
            int fetches = 0;
            ctl2.QrFetcher = url => { fetches++; return Task.FromResult((PngBytes, "image/png")); };
            Assert.IsType<BadRequestResult>(await ctl2.QrImage(601, "staff-session"));
            Assert.Equal(0, fetches);

            await using var f3 = await Fixture.Create();
            await SeedQrPass(f3, "https://dimg04.c-ctrip.com/images/cache-test-fail.png");
            await using var db3 = f3.NewContext();
            var ctl3 = f3.Controller(db3);
            ctl3.QrFetcher = url => throw new InvalidOperationException("boom");
            var failed = Assert.IsType<StatusCodeResult>(await ctl3.QrImage(601, "staff-session"));
            Assert.Equal(502, failed.StatusCode);
        }

        // ---------------- 确认失败前先核对供应商 ----------------

        [Theory]
        [InlineData(SkipassSaleRules.SupplierOrderKind.NoOrder, SkipassSaleRules.GiveUpAction.ConfirmFailedAndRefund)]
        [InlineData(SkipassSaleRules.SupplierOrderKind.Cancelled, SkipassSaleRules.GiveUpAction.ConfirmFailedAndRefund)]
        [InlineData(SkipassSaleRules.SupplierOrderKind.LiveWithCode, SkipassSaleRules.GiveUpAction.RecordIssued)]
        [InlineData(SkipassSaleRules.SupplierOrderKind.LiveWithoutCode, SkipassSaleRules.GiveUpAction.CancelThenConfirm)]
        [InlineData(SkipassSaleRules.SupplierOrderKind.Unknown, SkipassSaleRules.GiveUpAction.Wait)]
        public void 超时后按供应商那边的订单情况决定(SkipassSaleRules.SupplierOrderKind kind, SkipassSaleRules.GiveUpAction expect)
        {
            Assert.Equal(expect, SkipassSaleRules.DecideGiveUp(kind));
        }

        // 把 501 设成「出票中超过 31 分钟」，然后跑一轮 RefreshIssuing
        static async Task<(Fixture f, SkiPassController ctl)> StuckLongAgo(Func<SkiPassController, Task>? tweak = null)
        {
            var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using (var seed = f.NewContext())
            {
                var p = await seed.skiPass.FirstAsync(x => x.id == 501);
                p.booking_now = true;
                p.update_date = DateTime.Now.AddMinutes(-31);
                seed.skiPass.Update(p);
                await seed.SaveChangesAsync();
            }
            return (f, null!);
        }

        [Fact]
        public async Task 超时_供应商那边有订单且有取票码_补记订单号_不判失败不退款()
        {
            var (f, _) = await StuckLongAgo();
            await using var _f = f;
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierOrderChecker = (pass, src) => Task.FromResult(new SkiPassController.SupplierOrderCheck(SkipassSaleRules.SupplierOrderKind.LiveWithCode, "1222999999"));
                await ctl.RefreshIssuing();
            }
            await using var check = f.NewContext();
            var pass = await check.skiPass.FirstAsync(p => p.id == 501);
            Assert.Equal("1222999999", pass.reserve_no);
            Assert.Equal(0, pass.is_cancel);
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
        }

        [Fact]
        public async Task 超时_供应商那边有订单没有取票码_先取消并确认已取消才退款_没确认就不退()
        {
            // 取消没确认：不退款，票还在出票中
            var (f, _) = await StuckLongAgo();
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierOrderChecker = (pass, src) => Task.FromResult(new SkiPassController.SupplierOrderCheck(SkipassSaleRules.SupplierOrderKind.LiveWithoutCode, "1222888888"));
                string? cancelled = null;
                ctl.SupplierOrderCanceller = (orderId, src) => { cancelled = orderId; return Task.FromResult(false); };
                await ctl.RefreshIssuing();
                Assert.Equal("1222888888", cancelled);
            }
            await using (var check = f.NewContext())
            {
                Assert.Equal(0, (await check.skiPass.FirstAsync(p => p.id == 501)).is_cancel);
                Assert.Empty(await check.orderPaymentRefund.ToListAsync());
            }
            // 取消已确认：判定出票失败并退这一张的款
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierOrderChecker = (pass, src) => Task.FromResult(new SkiPassController.SupplierOrderCheck(SkipassSaleRules.SupplierOrderKind.LiveWithoutCode, "1222888888"));
                ctl.SupplierOrderCanceller = (orderId, src) => Task.FromResult(true);
                await ctl.RefreshIssuing();
            }
            await using var after = f.NewContext();
            Assert.Equal(-2, (await after.skiPass.FirstAsync(p => p.id == 501)).is_cancel);
            var refunds = await after.orderPaymentRefund.ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(579, refunds[0].amount);
            await f.DisposeAsync();
        }

        [Fact]
        public async Task 超时_核对不了供应商订单_什么都不做_不退款()
        {
            var (f, _) = await StuckLongAgo();
            await using var _f = f;
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierOrderChecker = (pass, src) => Task.FromResult(new SkiPassController.SupplierOrderCheck(SkipassSaleRules.SupplierOrderKind.Unknown, null));
                await ctl.RefreshIssuing();
                await ctl.RefreshIssuing();
            }
            await using var check = f.NewContext();
            var pass = await check.skiPass.FirstAsync(p => p.id == 501);
            Assert.Equal(0, pass.is_cancel);
            Assert.Null(pass.reserve_no);
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
        }

        [Theory]
        [InlineData(SkipassSaleRules.SupplierOrderKind.NoOrder)]
        [InlineData(SkipassSaleRules.SupplierOrderKind.Cancelled)]
        public async Task 超时_供应商那边没有订单或已取消_确认失败并退这一张的款(SkipassSaleRules.SupplierOrderKind kind)
        {
            var (f, _) = await StuckLongAgo();
            await using var _f = f;
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierOrderChecker = (pass, src) => Task.FromResult(new SkiPassController.SupplierOrderCheck(kind, null));
                await ctl.RefreshIssuing();
            }
            await using var check = f.NewContext();
            Assert.Equal(-2, (await check.skiPass.FirstAsync(p => p.id == 501)).is_cancel);
            var refunds = await check.orderPaymentRefund.ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(501, refunds[0].skipass_id);
        }

        // ---------------- 已取票检查的轮询节奏 ----------------

        [Theory]
        [InlineData(6, 59, 59, false)]
        [InlineData(7, 0, 0, true)]
        [InlineData(12, 30, 0, true)]
        [InlineData(20, 59, 59, true)]
        [InlineData(21, 0, 0, false)]
        [InlineData(23, 30, 0, false)]
        [InlineData(3, 0, 0, false)]
        public void 已取票检查只在早7点到晚9点之间(int h, int m, int sec, bool expect)
        {
            Assert.Equal(expect, SkipassSaleRules.InPickupWindow(new DateTime(2026, 11, 1, h, m, sec)));
        }

        [Fact]
        public void 已取票检查每5分钟一次_后台每分钟醒一次的时间漂移不影响()
        {
            var t0 = new DateTime(2026, 11, 1, 10, 0, 0);
            Assert.True(SkipassSaleRules.ShouldCheckPickup(t0, null));                           // 第一次
            Assert.False(SkipassSaleRules.ShouldCheckPickup(t0.AddMinutes(1), t0));
            Assert.False(SkipassSaleRules.ShouldCheckPickup(t0.AddMinutes(4), t0));
            Assert.True(SkipassSaleRules.ShouldCheckPickup(t0.AddMinutes(4).AddSeconds(45), t0)); // 每分钟 +几秒漂移，第 5 次醒来时差几秒不到 5 分钟，也要查
            Assert.True(SkipassSaleRules.ShouldCheckPickup(t0.AddMinutes(5), t0));
            Assert.True(SkipassSaleRules.ShouldCheckPickup(t0.AddMinutes(30), t0));
        }

        [Fact]
        public void 已取票检查窗口外一律不查_哪怕很久没查过()
        {
            var last = new DateTime(2026, 11, 1, 20, 50, 0);
            Assert.False(SkipassSaleRules.ShouldCheckPickup(new DateTime(2026, 11, 1, 21, 5, 0), last));
            Assert.False(SkipassSaleRules.ShouldCheckPickup(new DateTime(2026, 11, 2, 6, 30, 0), last));
            Assert.True(SkipassSaleRules.ShouldCheckPickup(new DateTime(2026, 11, 2, 7, 0, 0), last)); // 次日 7 点第一轮
        }

        [Theory]
        [InlineData(0)]
        [InlineData(14)]
        public async Task 已取票检查_按游玩日期过滤的查询能正常执行_没有供应商订单号的票直接跳过(int recentDays)
        {
            await using var f = await Fixture.Create();
            await SeedPaidCartOrder(f, payMethod: "线下"); // 三张票都没有 reserve_no，不会发出网络请求
            await using var db = f.NewContext();
            await f.Controller(db).RefreshUsedAll(recentDays);
            await using var check = f.NewContext();
            Assert.All(await check.skiPass.ToListAsync(), p => Assert.Equal(0, p.is_used));
        }

        // ---------------- 退票留痕：谁、什么时候、提交了什么、供应商反馈了什么 ----------------

        static async Task SeedIssuedPass(Fixture f)
        {
            await SeedPaidCartOrder(f, payMethod: "线下");
            await using var seed = f.NewContext();
            var p = await seed.skiPass.FirstAsync(x => x.id == 501);
            p.reserve_no = "1222500001";
            seed.skiPass.Update(p);
            await seed.SaveChangesAsync();
        }

        static async Task<List<CoreDataModLog>> LogsOf(Fixture f, int skipassId)
        {
            await using var db = f.NewContext();
            return await db.coreDataModLog.Where(l => l.table_name == "ski_pass" && l.key_value == skipassId).OrderBy(l => l.id).ToListAsync();
        }

        [Fact]
        public async Task 退票_供应商即时确认_按这一张退款_每一步都留痕()
        {
            await using var f = await Fixture.Create();
            await SeedIssuedPass(f);
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierCancelSubmitter = (pass, src) => Task.FromResult(new SkiPassController.SupplierCancelFeedback(1, "取消成功", "7069756", 579));
                var result = await ctl.Cancel(501, "staff-session");
                Assert.IsType<OkObjectResult>(result.Result);
            }
            await using var check = f.NewContext();
            Assert.Equal(1, (await check.skiPass.FirstAsync(p => p.id == 501)).is_cancel);
            var refunds = await check.orderPaymentRefund.Where(r => r.order_id == 900).ToListAsync();
            Assert.Single(refunds);
            Assert.Equal(579, refunds[0].amount);
            Assert.Equal(501, refunds[0].skipass_id);

            var logs = await LogsOf(f, 501);
            Assert.Equal(new[] { "退票申请提交", "供应商退票反馈", "退款未发出" }, logs.Select(l => l.scene).ToArray());
            Assert.Equal(10, logs[0].member_id);           // 谁点的
            Assert.Equal(28, logs[0].staff_id);
            Assert.Contains("1222500001", logs[0].manual_memo);
            Assert.Contains("cancelState=1", logs[1].manual_memo); // 供应商反馈了什么
            Assert.Contains("取消成功", logs[1].manual_memo);
            Assert.Contains("cancelId=7069756", logs[1].manual_memo);
            Assert.All(logs, l => Assert.True(DateTime.Now - l.create_date < TimeSpan.FromMinutes(1))); // 什么时候
        }

        [Fact]
        public async Task 退票_供应商提交待审核_不退款_记下提交和反馈()
        {
            await using var f = await Fixture.Create();
            await SeedIssuedPass(f);
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierCancelSubmitter = (pass, src) => Task.FromResult(new SkiPassController.SupplierCancelFeedback(2, "取消申请已提交", "7069757", 0));
                await ctl.Cancel(501, "staff-session");
            }
            await using var check = f.NewContext();
            var pass = await check.skiPass.FirstAsync(p => p.id == 501);
            Assert.Equal(2, pass.is_cancel);
            Assert.Contains("取消申请已提交", pass.memo);
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
            var logs = await LogsOf(f, 501);
            Assert.Equal(new[] { "退票申请提交", "供应商退票反馈" }, logs.Select(l => l.scene).ToArray());
            Assert.Contains("cancelState=2", logs[1].manual_memo);
        }

        [Fact]
        public async Task 退票_向供应商提交出错_标成取消失败_不退款_记下错误()
        {
            await using var f = await Fixture.Create();
            await SeedIssuedPass(f);
            await using (var db = f.NewContext())
            {
                var ctl = f.Controller(db);
                ctl.SupplierCancelSubmitter = (pass, src) => throw new InvalidOperationException("供应商接口超时");
                await ctl.Cancel(501, "staff-session");
            }
            await using var check = f.NewContext();
            Assert.Equal(-1, (await check.skiPass.FirstAsync(p => p.id == 501)).is_cancel);
            Assert.Empty(await check.orderPaymentRefund.ToListAsync());
            var logs = await LogsOf(f, 501);
            Assert.Equal(new[] { "退票申请提交", "供应商退票出错" }, logs.Select(l => l.scene).ToArray());
            Assert.Contains("供应商接口超时", logs[1].manual_memo);
        }

        [Fact]
        public async Task 确认出票失败_留痕写明原因()
        {
            var (f, _) = await StuckLongAgo();
            await using var _f = f;
            await using (var db = f.NewContext())
            {
                await f.Controller(db).RefreshIssuing();
            }
            var logs = await LogsOf(f, 501);
            Assert.Contains("确认出票失败", logs.Select(l => l.scene));
            Assert.Contains("供应商那边没有这张票的有效订单", logs.First(l => l.scene == "确认出票失败").manual_memo);
            Assert.Contains("退款未发出", logs.Select(l => l.scene)); // 夹具里是线下付款，不会真发微信退款
        }

        // ---------------- 夹具 ----------------

        static SkipassCartItem Item(int productId, string cell, string name = "张三", DateTime? date = null, int count = 1)
            => new() { productId = productId, cell = cell, name = name, date = date ?? D0, count = count };

        // 一个已付款的购物车订单：501 (579)、502 (399)、503 (579) 三张票，支付 1557
        static async Task SeedPaidCartOrder(Fixture f, string payMethod)
        {
            await using var db = f.NewContext();
            db.order.Add(new Order { id = 900, type = "雪票", member_id = 10, total_amount = 1557, paying_amount = 1557, valid = 1, create_date = DateTime.Now });
            db.OrderPayment.Add(new OrderPayment { id = 800, order_id = 900, pay_method = payMethod, status = "支付成功", amount = 1557, mch_id = 11, valid = 1 });
            db.skiPass.AddRange(
                NewPass(501, 579), NewPass(502, 399), NewPass(503, 579));
            await db.SaveChangesAsync();
        }

        static SnowmeetApi.Models.SkiPass NewPass(int id, double price) => new()
        {
            id = id, order_id = 900, member_id = 10, product_id = 901, resort = "万龙", product_name = "p", count = 1,
            deal_price = price, valid = 1, contact_cell = "13501177897", contact_name = "张三", reserve_date = D0, is_cancel = 0
        };

        sealed class TestHttp : IHttpContextAccessor { public HttpContext? HttpContext { get; set; } = new DefaultHttpContext(); }

        sealed class Fixture : IAsyncDisposable
        {
            readonly SqliteConnection connection;
            public IConfiguration Config { get; } = new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?> { ["Settings:AppId"] = "local-test-app" }).Build();
            public IHttpContextAccessor Http { get; } = new TestHttp();
            public Dictionary<string, double> Balances { get; } = new() { ["万龙自我游"] = 100000, ["大好河山"] = 100000 };
            public bool BalanceFails { get; set; }

            Fixture(SqliteConnection c) { connection = c; }

            public ApplicationDBContext NewContext() => new(new DbContextOptionsBuilder<ApplicationDBContext>()
                .UseSqlite(connection).UseQueryTrackingBehavior(QueryTrackingBehavior.NoTracking).Options);

            // 供应商订单核对默认「没有订单」、取消默认「已确认取消」：测试里不发真实请求，需要别的结果时在测试里改
            public SkiPassController Controller(ApplicationDBContext db) =>
                new(db, Config, Http)
                {
                    BalanceProvider = source => BalanceFails
                        ? Task.FromException<double>(new InvalidOperationException("供应商接口不可用"))
                        : Task.FromResult(Balances.TryGetValue(source, out var b) ? b : 0),
                    SupplierOrderChecker = (pass, source) => Task.FromResult(new SkiPassController.SupplierOrderCheck(SkipassSaleRules.SupplierOrderKind.NoOrder, null)),
                    SupplierOrderCanceller = (orderId, source) => Task.FromResult(true)
                };

            public static async Task<Fixture> Create()
            {
                var connection = new SqliteConnection("Data Source=:memory:;Foreign Keys=False");
                await connection.OpenAsync();
                var f = new Fixture(connection);
                await using var db = new ApplicationDBContext(new DbContextOptionsBuilder<ApplicationDBContext>().UseSqlite(connection).Options);
                await db.Database.EnsureCreatedAsync();
                db.member.Add(new Member { id = 10, real_name = "店员", gender = "男" });
                db.member.Add(new Member { id = 11, real_name = "顾客", gender = "男" });
                db.Set<Staff>().Add(new Staff { id = 28, title_level = 300, valid = 1 });
                db.Set<Staff>().Add(new Staff { id = 29, title_level = 100, valid = 1 });
                db.Set<SocialAccountForJob>().Add(new SocialAccountForJob { id = 1, member_id = 10, wechat_mini_openid = "staff-openid" });
                db.Set<StaffSocialAccount>().Add(new StaffSocialAccount { staff_id = 28, social_account_id = 1, valid = 1 });
                db.miniSession.Add(new MiniSession { session_key = "staff-session", session_type = "wechat_mini_openid", member_id = 10,
                    wechat_openid = "staff-openid", valid = 1, expire_date = DateTime.Now.AddHours(1) });
                db.miniSession.Add(new MiniSession { session_key = "customer-session", session_type = "wechat_mini_openid", member_id = 11,
                    wechat_openid = "customer-openid", valid = 1, expire_date = DateTime.Now.AddHours(1) });
                db.product.Add(new Product { id = 901, name = "【万龙】全雪区日场4小时雪票-11.6", type = "雪票", sale_price = 579, market_price = 579, cost = 299, hidden = 0 });
                db.skiPassProduct.Add(new SnowmeetApi.Models.SkiPassProduct { product_id = 901, resort = "万龙", source = "万龙自我游",
                    third_party_no = "1", rules = "", tags = "", available_days = "", unavailable_days = "" });
                db.product.Add(new Product { id = 902, name = "【万龙】全雪区日场1天雪票-11.6", type = "雪票", sale_price = 399, market_price = 399, cost = 371, hidden = 0 });
                db.skiPassProduct.Add(new SnowmeetApi.Models.SkiPassProduct { product_id = 902, resort = "万龙", source = "大好河山",
                    third_party_no = "2", rules = "", tags = "", available_days = "", unavailable_days = "" });
                foreach (DateTime d in new[] { D0, D1 })
                {
                    db.skipassDailyPrice.Add(new SkipassDailyPrice { product_id = 901, third_party_id = "1", reserve_date = d, settlementPrice = 299,
                        salePrice = 579, marketPrice = 579, deal_price = 579, day_type = "平日", valid = 1 });
                    db.skipassDailyPrice.Add(new SkipassDailyPrice { product_id = 902, third_party_id = "2", reserve_date = d, settlementPrice = 371,
                        salePrice = 399, marketPrice = 399, deal_price = 399, day_type = "平日", valid = 1 });
                }
                await db.SaveChangesAsync();
                return f;
            }

            public async ValueTask DisposeAsync() { await connection.DisposeAsync(); }
        }
    }
}
