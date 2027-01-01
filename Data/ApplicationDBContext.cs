using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Models;
using wechat_miniapp_base.Models;
using System;
using System.Data.Common;
using System.Threading;
using System.Threading.Tasks;
using SKIT.FlurlHttpClient.Wechat.TenpayV3.Models;
using SnowmeetApi.Models.UTV;
using SnowmeetApi.Models.Rent;
using SnowmeetApi.Models.Fnb;
using SnowmeetApi.Services;

//using Aop.Api.Domain;
namespace SnowmeetApi.Data
{
    public class ApplicationDBContext : DbContext
    {
        public ApplicationDBContext(DbContextOptions<ApplicationDBContext> options)
            : base(options)
        {

        }
        // 最近一次读到的品牌清单，读实体时按编号填名字用（见 BrandNameFillInterceptor）
        internal BrandCatalog? ReadCatalog { get; set; }
        // 这个上下文读过几次品牌清单（测试用来确认读取次数不随记录条数增长）
        internal int CatalogLoads { get; set; }
        // 调用方开着事务时写品牌用的单独连接。只有测试设它：SQLite 默认不单开（见 BrandWriter.SeparateConnection）
        internal Func<DbConnection>? BrandConnectionFactory { get; set; }
        /// <summary>这个上下文里保存时新建的品牌记在哪个员工名下；知道操作员工的保存入口先设它。</summary>
        public int? BrandStaffId { get; set; }

        // 无参的 SaveChanges / SaveChangesAsync 也走下面两个
        public override int SaveChanges(bool acceptAllChangesOnSuccess)
        {
            // 保存前按品牌名定品牌编号；保存失败时内存里的实体恢复原样（见 BrandIdStamping）
            var brands = BrandIdStamping.Apply(this);
            bool saved = false;
            try
            {
                int rows = base.SaveChanges(acceptAllChangesOnSuccess);
                saved = true;
                return rows;
            }
            finally { brands.Complete(saved); }
        }

        public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
        {
            var brands = await BrandIdStamping.ApplyAsync(this, cancellationToken);
            bool saved = false;
            try
            {
                int rows = await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
                saved = true;
                return rows;
            }
            finally { brands.Complete(saved); }
        }

        protected override void OnConfiguring(DbContextOptionsBuilder optionsBuilder)
        {
            base.OnConfiguring(optionsBuilder);
            // 读养护记录、顾客装备、季卡时，按品牌编号填名字
            optionsBuilder.AddInterceptors(BrandNameFillInterceptor.Instance);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {
            // 万龙自动分账成功后禁止隐匿：这三张表有数据库触发器，SQL Server 写入不能直接使用 OUTPUT。
            if (Database.IsSqlServer())
            {
                modelBuilder.Entity<Order>().ToTable(t => t.UseSqlOutputClause(false));
                modelBuilder.Entity<OrderShare>().ToTable(t => t.UseSqlOutputClause(false));
                modelBuilder.Entity<PaymentShare>().ToTable(t => t.UseSqlOutputClause(false));
            }
            modelBuilder.Entity<RestaurantOrder>().HasIndex(x => new { x.order_id, x.id });
            modelBuilder.Entity<RestaurantOrder>().HasIndex(x => new { x.order_id, x.is_original }).IsUnique().HasFilter("[is_original] = 1");
            modelBuilder.Entity<RestaurantOrder>().HasIndex(x => x.request_id).IsUnique();
            modelBuilder.Entity<RestaurantOrder>().Property(x => x.discount_amount).HasPrecision(18, 2);
            modelBuilder.Entity<RestaurantOrder>().Property(x => x.amount).HasPrecision(18, 2);
            modelBuilder.Entity<RestaurantSelfPaySession>().Property(x => x.bill_amount).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrder>().HasIndex(x => x.order_no).IsUnique();
            modelBuilder.Entity<MeituanOrder>().Property(x => x.amount).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrder>().Property(x => x.receivable).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrder>().Property(x => x.payed).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrder>().Property(x => x.income).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrder>().Property(x => x.discount).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrderLink>().Property(x => x.amount_diff).HasPrecision(18, 2);
            modelBuilder.Entity<MeituanOrderLink>()
                .HasOne(x => x.meituanOrder).WithMany(x => x.links).HasForeignKey(x => x.meituan_order_id);
            modelBuilder.Entity<MeituanOrderModLog>()
                .HasOne(x => x.meituanOrder).WithMany(x => x.modLogs).HasForeignKey(x => x.meituan_order_id);
            FnbSchemaConfiguration.Configure(modelBuilder, Database.IsSqlServer());
            CoachSchemaConfiguration.Configure(modelBuilder);
            TrialReservationSchemaConfiguration.Configure(modelBuilder);
            modelBuilder.Entity<StaffCouponBatch>().HasIndex(x => new { x.staff_id, x.request_id }).IsUnique();
            modelBuilder.Entity<StaffCouponBatchTicket>().HasIndex(x => x.batch_id);
            modelBuilder.Entity<RentalSeasonCardUse>().HasIndex(x => new { x.card_id, x.rental_date })
                .IsUnique().HasFilter("[valid] = 1");
            modelBuilder.Entity<RentalSeasonCardUse>().HasIndex(x => x.rental_detail_id)
                .IsUnique().HasFilter("[valid] = 1");
            IntroducerSchemaConfiguration.Configure(modelBuilder);
            ShareBatchSchemaConfiguration.Configure(modelBuilder, Database.IsSqlite());
            BrandIdSchemaConfiguration.Configure(modelBuilder, Database.IsSqlite());
            // 会员列表「只看 VIP」走这个索引：WHERE is_vip = 1 ORDER BY id DESC（线上由 sql/2026-11-09_member_is_vip.sql 建）
            modelBuilder.Entity<Member>().HasIndex(m => new { m.is_vip, m.id }).HasDatabaseName("ix_member_is_vip");
            // 养护首单：member 表上两个可空列，用与 Member 共用 member 表的另一个实体读写（见 MemberCareFirstOrder）
            modelBuilder.Entity<MemberCareFirstOrder>().HasOne<Member>().WithOne().HasForeignKey<MemberCareFirstOrder>(x => x.member_id);
            // 顾客昵称、头像：member 表上三个可空列，同样用共表的另一个实体读写（见 MemberProfile）
            modelBuilder.Entity<MemberProfile>().HasOne<Member>().WithOne().HasForeignKey<MemberProfile>(x => x.member_id);
            modelBuilder.Entity<MemberEquipment>().HasIndex(x => new { x.member_id, x.valid, x.id }).HasDatabaseName("IX_member_equipment_member_valid");
            modelBuilder.Entity<Order>().Property(x => x.order_source).HasColumnType("varchar(32)");
            modelBuilder.Entity<Order>().Property(x => x.source_order_no).HasColumnType("varchar(128)");
            modelBuilder.Entity<Order>().Property(x => x.type).IsUnicode(false);
            modelBuilder.Entity<Order>().Property(x => x.shop).IsUnicode(false);
            modelBuilder.Entity<Order>().Property(x => x.pay_option).IsUnicode(false);
            modelBuilder.Entity<OrderPayment>().Property(x => x.pay_method).IsUnicode(false);
            modelBuilder.Entity<OrderPayment>().Property(x => x.status).IsUnicode(false);
            modelBuilder.Entity<MaintainLive>().HasKey(c => c.id);
            //modelBuilder.Entity<Brand>().HasNoKey();
            modelBuilder.Entity<Models.Users.UnionId>().HasKey(u => new { u.union_id, u.open_id });
            modelBuilder.Entity<Models.DD.ExtendedProperties>().HasNoKey();
            modelBuilder.Entity<Models.DD.SysColumn>().HasNoKey();
            modelBuilder.Entity<OldWeixinReceive>().HasNoKey();
            modelBuilder.Entity<SnowmeetApi.Models.Maintain.MaintainReport>().HasNoKey();
            modelBuilder.Entity<Models.SaleReport>().HasNoKey();
            modelBuilder.Entity<Models.EPaymentDailyReport>().HasKey(e => new { e.biz_date, e.mch_id, e.pay_method });


            //modelBuilder.Entity<SkipassDailyPrice>().HasOne<Models.SkiPassProduct>().WithMany(s => s.dailyPrice).HasForeignKey(s => s.product_id);
            
            modelBuilder.Entity<Brand>().HasKey(b => new { b.brand_name, b.brand_type });
            modelBuilder.Entity<Member>().HasMany<RentOrderLog>().WithOne(m => m.member).HasForeignKey(r => r.oper_member_id);
            
            //modelBuilder.Entity<Mi7ExportedSaleDetail>().HasNoKey();
            

            /////////////new season
            modelBuilder.Entity<MiniSession>().HasKey(m => new { m.session_key, m.session_type });
            modelBuilder.Entity<Brand>().HasKey(m => new { m.brand_name, m.brand_type });
            modelBuilder.Entity<RentProductDetailInfo>().HasKey(i => new { i.field_id, i.product_id });
            modelBuilder.Entity<RentProductDetailInfo>().HasKey(i => new { i.product_id, i.field_id });
            modelBuilder.Entity<GuarantyPayment>().HasKey(g => new { g.guaranty_id, g.payment_id });
            //modelBuilder.Entity<CareImage>().HasKey(c => new { c.care_id, c.image_id });
        }
        public DbSet<MaintainLive> MaintainLives { get; set; }
        public DbSet<Models.Users.MToken> MTokens { get; set; }
        public DbSet<Models.Users.UnionId> UnionIds { get; set; }
        public DbSet<Models.Users.MiniAppUser> MiniAppUsers { get; set; }
        public DbSet<Models.Users.OfficialAccoutUser> officialAccoutUsers { get; set; }
        public DbSet<OrderOnline> OrderOnlines { get; set; }
        public DbSet<WepayKey> wepayKeys { get; set; }
        //public DbSet<WepayOrder> WepayOrders { get; set; }
        //public DbSet<OrderOnlineTemp> OrderOnlineTemp { get; set; }
        //public DbSet<WepayOrderRefund> WePayOrderRefund { get; set; }
        public DbSet<OrderOnlineDetail> OrderOnlineDetails { get; set; }
        public DbSet<Experience> Experience { get; set; }

        public DbSet<BltDevice> BltDevice { get; set; }

        public DbSet<SummerMaintain> SummerMaintain { get; set; }
        //public DbSet<Mi7Order> mi7Order { get; set; }

        public DbSet<ShopSaleInteract> ShopSaleInteract { get; set; }
        public DbSet<OrderPayment> OrderPayment { get; set; }

        public DbSet<UploadFile> UploadFile { get; set; }

        public DbSet<Models.Maintain.MaintainLog> MaintainLog { get; set; }
        public DbSet<Models.Background.BackgroundLoginSession> BackgroundLoginSession { get; set; }
        //public DbSet<Mi7OrderDetail> mi7OrderDetail { get; set; }
        
        public DbSet<Models.SkiPassProduct> skiPassProduct { get; set; }
        public DbSet<OAReceive> oAReceive { get; set; }
        public DbSet<TicketLog> ticketLog { get; set; }
        
        public DbSet<Models.Rent.RentOrder> RentOrder { get; set; }
        public DbSet<Models.Rent.RentItem> RentItem { get; set; }
        public DbSet<Models.Rent.RentOrderDetail> RentOrderDetail { get; set; }
        public DbSet<Models.DD.SysObject> sysObject { get; set; }
        public DbSet<Models.DD.SysType> sysType { get; set; }
        public DbSet<Models.DD.ExtendedProperties> extendedProperties { get; set; }
        public DbSet<Models.DD.SysColumn> sysColumn { get; set; }
        public DbSet<UTVTrip> utvTrip { get; set; }
        public DbSet<UTVUsers> utvUser { get; set; }
        public DbSet<UTVVehicleSchedule> utvVehicleSchedule { get; set; }
        public DbSet<Vehicle> vehicle { get; set; }
        public DbSet<UTVReserve> utvReserve { get; set; }
        public DbSet<UTVRentItem> utvrentItem { get; set; }
        public DbSet<UTVUserGroup> uTVUserGroups { get; set; }
        public DbSet<BusinessReport> businessReport { get; set; }
        public DbSet<Models.OldWeixinPaymentOrder> oldWeixinPaymentOrder { get; set; }
        public DbSet<Models.OldWeixinReceive> oldWxReceive { get; set; }
        public DbSet<Models.WepayBalance> wepayBalance { get; set; }
        public DbSet<Models.WepaySummary> wepaySummary { get; set; }
        public DbSet<Models.Users.Vip> vip { get; set; }
        public DbSet<Models.Maintain.MaintainReport> maintainReport { get; set; }

        public DbSet<Models.SaleReport> saleReport { get; set; }
        public DbSet<Models.IdList> idList { get; set; }
        public DbSet<Models.Rent.RentOrderDetailLog> rentOrderDetailLog { get; set; }
        public DbSet<Models.WepayFlowBill> wepayFlowBill { get; set; }
        public DbSet<Models.EPaymentDailyReport> ePaymentDailyReport { get; set; }
        public DbSet<Models.AlipayMchId> alipayMchId { get; set; }
        public DbSet<Models.Kol> kol { get; set; }
        public DbSet<Models.AliDownloadFlowBill> aliDownloadFlowBill { get; set; }
        //public DbSet<FinancialStatement> financialStatement { get; set; }
        public DbSet<RentProductImage> rentProductImage { get; set; }
        public DbSet<Models.School.Staff> schoolStaff { get; set; }
        public DbSet<Models.School.Course> schoolCourse { get; set; }
        public DbSet<Models.School.CourseStudent> courseStudent { get; set; }
        public DbSet<Models.SkiPass> skiPass { get; set; }
        public DbSet<Models.SkipassDailyPrice> skipassDailyPrice { get; set; }
        public DbSet<Models.Users.Referee> referee { get; set; }
        public DbSet<Models.ZiwoyouListOrder> ziwoyouOrder { get; set; }
        public DbSet<Models.Deposit.DepositTemplate> depositTemplate { get; set; }
        public DbSet<Models.Rent.RentAdditionalPayment> rentAdditionalPayment { get; set; }
        public DbSet<Models.Rent.RentOrderLog> rentOrderLog { get; set; }
        public DbSet<Models.Rent.RentReward> rentReward { get; set; }
        public DbSet<Models.Rent.RentRewardRefund> rentRewardRefund { get; set; }
        public DbSet<Models.PunchCard> punchCard { get; set; }
        public DbSet<CardOrderRefundBatch> cardOrderRefundBatch { get; set; }
        public DbSet<CareRefundApproval> careRefundApproval { get; set; }
        public DbSet<CardOrderRefundCard> cardOrderRefundCard { get; set; }
        public DbSet<Models.PunchCardUsed> punchCardUsed { get; set; }
        public DbSet<Models.MemberTag> memberTag { get; set; }
        public DbSet<Models.MemberTagPreset> memberTagPreset { get; set; }
        public DbSet<Models.Users.CellWhiteList> cellWhiteList { get; set; }
        public DbSet<Models.WebApiLog> webApiLog { get; set; }
        public DbSet<Models.AdminAiRequestLog> adminAiRequestLog { get; set; }
        //public DbSet<Models.StaffModLog> staffModLog {get; set;}
        public DbSet<Models.Mi7ExportedSaleList> mi7ExportedSaleList { get; set; }
        public DbSet<Models.Mi7ExportedSaleDetail> mi7ExportedSaleDetail { get; set; }















        //New Season
        public DbSet<Member> member { get; set; }
        public DbSet<MemberSocialAccount> memberSocialAccount { get; set; }
        public DbSet<Staff> staff { get; set; }
        public DbSet<StaffSocialAccount> staffSocialAccount { get; set; }
        public DbSet<SocialAccountForJob> socialAccountForJob { get; set; }
        public DbSet<StaffBindCode> staffBindCode { get; set; }
        public DbSet<Shop> shop { get; set; }
        public DbSet<Order> order { get; set; }
        public DbSet<MiniSession> miniSession { get; set; }
        public DbSet<OrderPayment> orderPayment { get; set; }
        public DbSet<OrderPaymentRefund> paymentRefund { get; set; }
        //public DbSet<Models.PaymentShare> paymentShare { get; set; }
        public DbSet<Models.CoreDataModLog> coreDataModLog { get; set; }
        public DbSet<Models.Retail> retail { get; set; }
        public DbSet<Models.Care> care { get; set; }
        public DbSet<Models.CareTask> careTask { get; set; }
        public DbSet<Brand> brand { get; set; }
        public DbSet<BrandAlias> brandAlias { get; set; }
        public DbSet<Series> series { get; set; }
        public DbSet<RentCategory> rentCategory { get; set; }
        public DbSet<RentPrice> rentPrice { get; set; }
        public DbSet<RentCategoryInfoField> rentCategoryInfoField { get; set; }
        public DbSet<RentProduct> rentProduct { get; set; }
        public DbSet<RentProductUnavailability> rentProductUnavailability { get; set; }
        public DbSet<TrialBoard> trialBoard { get; set; }
        public DbSet<TrialReservation> trialReservation { get; set; }
        public DbSet<RentProductDetailInfo> rentProductDetailInfo { get; set; }
        public DbSet<Rental> rental { get; set; }
        public DbSet<Models.RentalDetail> rentalDetail { get; set; }
        public DbSet<Models.RentItem> rentItem { get; set; }
        public DbSet<Guaranty> guaranty { get; set; }
        public DbSet<GuarantyPayment> guarantyPayment { get; set; }
        public DbSet<GuarantyTransfer> guarantyTransfer { get; set; }
        public DbSet<Models.DepositAccount> depositAccount { get; set; }
        public DbSet<Models.DepositBalance> depositBalance { get; set; }
        public DbSet<Models.ScanQrCode> scanQrCode { get; set; }
        public DbSet<Point> point { get; set; }
        public DbSet<RentPackage> rentPackage { get; set; }
        public DbSet<RentPackageCategory> rentPackageCategory { get; set; }
        public DbSet<Recept> recept { get; set; }
        public DbSet<Ticket> ticket { get; set; }
        public DbSet<TicketTemplate> ticketTemplate { get; set; }
        public DbSet<TicketShareBatch> ticketShareBatch { get; set; }
        public DbSet<TicketShareClaim> ticketShareClaim { get; set; }
        public DbSet<CareProxyDeposit> careProxyDeposit { get; set; }
        public DbSet<StaffCouponBatch> staffCouponBatch { get; set; }
        public DbSet<StaffCouponBatchTicket> staffCouponBatchTicket { get; set; }
        public DbSet<Coach> coach { get; set; }
        public DbSet<CoachCarePrice> coachCarePrice { get; set; }
        public DbSet<CoachPriceFloor> coachPriceFloor { get; set; }
        public DbSet<CoachCouponFloor> coachCouponFloor { get; set; }
        public DbSet<CoachCard> coachCard { get; set; }
        public DbSet<CoachCardTemplate> coachCardTemplate { get; set; }
        public DbSet<CoachCardUse> coachCardUse { get; set; }
        public DbSet<CoachCardOrderQuote> coachCardOrderQuote { get; set; }
        public DbSet<CoachCardRentalQuote> coachCardRentalQuote { get; set; }
        public DbSet<CoachCouponGrant> coachCouponGrant { get; set; }
        public DbSet<CoachCouponBatch> coachCouponBatch { get; set; }
        public DbSet<CoachCouponClaim> coachCouponClaim { get; set; }
        public DbSet<CoachCouponQuotaBatch> coachCouponQuotaBatch { get; set; }
        public DbSet<CoachCouponShare> coachCouponShare { get; set; }
        public DbSet<Introducer> introducer { get; set; }
        public DbSet<IntroducerRelationHistory> introducerRelationHistory { get; set; }
        public DbSet<DistributorCustomer> distributorCustomer { get; set; }
        public DbSet<DistributorOrder> distributorOrder { get; set; }
        public DbSet<ShareBatch> shareBatch { get; set; }
        public DbSet<MemberCareFirstOrder> memberCareFirstOrder { get; set; }
        public DbSet<MemberProfile> memberProfile { get; set; }
        public DbSet<MemberEquipment> memberEquipment { get; set; }
        public DbSet<CareDailyWorkload> careDailyWorkload { get; set; }
        public DbSet<Card> card { get; set; }
        public DbSet<Printer> printer { get; set; }
        public DbSet<PrintTask> printTask { get; set; }
        public DbSet<Category> category { get; set; }
        public DbSet<Product> product { get; set; }
        public DbSet<ProductImage> productImage { get; set; }
        public DbSet<CategoryProperty> categoryProperty { get; set; }
        public DbSet<CategoryPropertyOption> categoryPropertyOption { get; set; }
        public DbSet<ProductProperty> productProperty { get; set; }
        public DbSet<ProductStock> productStock { get; set; }
        public DbSet<Discount> discount { get; set; }
        public DbSet<FdOrder> fdOrder { get; set; }
        public DbSet<RestaurantOrder> restaurantOrder { get; set; }
        public DbSet<RestaurantOnAccountConfirm> restaurantOnAccountConfirm { get; set; }
        public DbSet<RestaurantSelfPaySession> restaurantSelfPaySession { get; set; }
        public DbSet<MeituanOrder> meituanOrder { get; set; }
        public DbSet<MeituanOrderLink> meituanOrderLink { get; set; }
        public DbSet<MeituanOrderModLog> meituanOrderModLog { get; set; }
        public DbSet<MeituanDishOutStock> meituanDishOutStock { get; set; }
        public DbSet<MeituanDishOutStockOp> meituanDishOutStockOp { get; set; }
        public DbSet<MeituanDishOutStockDelta> meituanDishOutStockDelta { get; set; }
        public DbSet<MeituanDishStocktake> meituanDishStocktake { get; set; }
        public DbSet<MeituanDishStocktakeLine> meituanDishStocktakeLine { get; set; }
        public DbSet<MeituanDishStocktakeDraft> meituanDishStocktakeDraft { get; set; }
        public DbSet<MeituanDishStockSort> meituanDishStockSort { get; set; }
        public DbSet<MeituanDishPlaceSort> meituanDishPlaceSort { get; set; }
        public DbSet<MeituanDishShortName> meituanDishShortName { get; set; }
        public DbSet<MeituanDishSpec> meituanDishSpec { get; set; }
        public DbSet<MeituanDishProduct> meituanDishProduct { get; set; }
        public DbSet<MeituanDishBatch> meituanDishBatch { get; set; }
        public DbSet<MeituanDishSupplier> meituanDishSupplier { get; set; }
        public DbSet<MeituanDishPlace> meituanDishPlace { get; set; }
        public DbSet<MeituanDishStocktakeLinePlace> meituanDishStocktakeLinePlace { get; set; }
        public DbSet<MeituanDishStocktakeDiff> meituanDishStocktakeDiff { get; set; }
        public DbSet<MeituanDishStocktakeDiffPlace> meituanDishStocktakeDiffPlace { get; set; }
        public DbSet<RentalPricePreset> rentalPricePreset { get; set; }
        public DbSet<RentalBenefitPreference> rentalBenefitPreference { get; set; }
        public DbSet<RentalBenefitRentalPreference> rentalBenefitRentalPreference { get; set; }
        public DbSet<RentalBenefitDetailPreference> rentalBenefitDetailPreference { get; set; }
        public DbSet<RentalBenefitSettlement> rentalBenefitSettlement { get; set; }
        public DbSet<RentalSeasonCardUse> rentalSeasonCardUse { get; set; }
        public DbSet<CareImage> careImage { get; set; }
        public DbSet<OrderPaymentRefund> orderPaymentRefund { get; set; }
        public DbSet<RentItemLog> rentItemLog { get; set; }
        public DbSet<OrderShareRelation> orderShareRelation {get; set;}
        public DbSet<ShareRelationBind> shareRelationBind {get; set;}
        public DbSet<OrderShare> orderShare {get; set;}
        public DbSet<PaymentShare> paymentShare {get; set;}
        public DbSet<ServiceMessage> serviceMessage { get; set; }
        public DbSet<TemplateMessage> templateMessage { get; set; }
        public DbSet<BizReferee> bizReferee { get; set;}
        public DbSet<RentCategoryAssociate> rentCategoryAssociate {get; set;}
        public DbSet<RetailImage> retailImage { get; set; }
        public DbSet<ProductTicketTemplate> productTicketTemplate {get; set;}
        public DbSet<Models.Fnb.FnbMaterialBatch> fnbMaterialBatch { get; set; }
        public DbSet<Models.Fnb.FnbMaterialAlertLog> fnbMaterialAlertLog { get; set; }
        public DbSet<FnbUnit> fnbUnit { get; set; }
        public DbSet<FnbArea> fnbArea { get; set; }
        public DbSet<FnbAreaImage> fnbAreaImage { get; set; }
        public DbSet<FnbBatchDetail> fnbBatchDetail { get; set; }
        public DbSet<FnbRequest> fnbRequest { get; set; }
        public DbSet<FnbSupply> fnbSupply { get; set; }
        public DbSet<FnbSupplyMovement> fnbSupplyMovement { get; set; }
        public DbSet<FnbTool> fnbTool { get; set; }
        public DbSet<FnbToolLog> fnbToolLog { get; set; }
        public DbSet<FnbCheckItem> fnbCheckItem { get; set; }
        public DbSet<FnbCheckSheet> fnbCheckSheet { get; set; }
        public DbSet<FnbCheckLine> fnbCheckLine { get; set; }
        public DbSet<FnbCheckHandling> fnbCheckHandling { get; set; }
        public DbSet<FnbAlertDelivery> fnbAlertDelivery { get; set; }
        public DbSet<FnbCategory> fnbCategory { get; set; }
        public DbSet<FnbItem> fnbItem { get; set; }
        public DbSet<FnbItemForm> fnbItemForm { get; set; }
        public DbSet<FnbPurchaseSpec> fnbPurchaseSpec { get; set; }
        public DbSet<FnbBatch> fnbBatch { get; set; }
        public DbSet<FnbBatchImage> fnbBatchImage { get; set; }
        public DbSet<FnbStockOperation> fnbStockOperation { get; set; }
        public DbSet<FnbStockView> fnbStockView { get; set; }
        public DbSet<FnbLossView> fnbLossView { get; set; }
        // 以下旧类型访问器仅保留供未迁移源码编译；Configure 明确 Ignore，不能查询或写入。
        public DbSet<FnbMaterialCategory> fnbMaterialCategory { get; set; }
        public DbSet<FnbShelfLifeRule> fnbShelfLifeRule { get; set; }
        public DbSet<FnbMaterialItem> fnbMaterialItem { get; set; }
        public DbSet<FnbMaterialBatchStock> fnbMaterialBatchStock { get; set; }
        public DbSet<FnbDishSpec> fnbDishSpec { get; set; }
        public DbSet<FnbRecipe> fnbRecipe { get; set; }
        public DbSet<FnbRecipeLine> fnbRecipeLine { get; set; }
        public DbSet<FnbOrder> fnbOrder { get; set; }
        public DbSet<FnbOrderLine> fnbOrderLine { get; set; }
        public DbSet<FnbOrderImport> fnbOrderImport { get; set; }
        public DbSet<FnbStockDocument> fnbStockDocument { get; set; }
        public DbSet<FnbStockDocumentLine> fnbStockDocumentLine { get; set; }
        public DbSet<FnbStockMovement> fnbStockMovement { get; set; }
        public DbSet<FnbStocktakeLine> fnbStocktakeLine { get; set; }
        public DbSet<FnbMaterialStockView> fnbMaterialStockView { get; set; }
        public DbSet<FnbMaterialLossView> fnbMaterialLossView { get; set; }
    }
}
