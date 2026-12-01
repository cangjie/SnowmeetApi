using System;
using System.Data.Common;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Data;

/// <summary>
/// 从库里读出养护记录、顾客装备、季卡时，有品牌编号就把品牌现在的名字填进原来的文字字段（设计五之 4），
/// 页面、标签打印、取板通知和线上旧版小程序照旧读文字字段。只改读出来的对象，不改库。
/// 投影查询（Select 出部分字段）不经过这里，要自己用 <see cref="BrandCatalog.Display"/> 换名字。
///
/// 品牌清单在主查询打开读取器之前读完（生产连接没开 MARS，不能边读主查询边查品牌表）；
/// 每条涉及品牌编号的查询都重读，不跨查询缓存，改名、合并后马上读到新名字。
/// </summary>
internal sealed class BrandNameFillInterceptor : DbCommandInterceptor, IMaterializationInterceptor
{
    // 全程只能用这一个实例：每个上下文新建一个的话，EF 会为每个实例另建一套内部服务，数量一多直接报错
    internal static readonly BrandNameFillInterceptor Instance = new();
    /// <summary>打了这个标记的查询要的是库里原样的值（保存时核对原来的品牌），不为它读品牌清单。</summary>
    internal const string RawReadTag = "brand-raw-read";

    private BrandNameFillInterceptor() { }

    public override InterceptionResult<DbDataReader> ReaderExecuting(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result)
    {
        if (NeedsCatalog(command, eventData) is { } db)
        {
            db.ReadCatalog = BrandCatalog.Load(command.Connection!, command.Transaction, db.Database.IsSqlServer());
            db.CatalogLoads++;
        }
        return result;
    }

    public override async ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
        DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
    {
        if (NeedsCatalog(command, eventData) is { } db)
        {
            db.ReadCatalog = await BrandCatalog.LoadAsync(command.Connection!, command.Transaction, db.Database.IsSqlServer(), cancellationToken);
            db.CatalogLoads++;
        }
        return result;
    }

    public object InitializedInstance(MaterializationInterceptionData materializationData, object entity)
    {
        var context = materializationData.Context;
        switch (entity)
        {
            case Care care when care.brand_id != null:
                care.brand = Name(context, care.brand_id.Value) ?? care.brand;
                break;
            case MemberEquipment equipment when equipment.brand_id != null:
                equipment.brand = Name(context, equipment.brand_id.Value) ?? equipment.brand;
                break;
            case PunchCard card when card.equip_brand_id != null:
                card.equip_brand = Name(context, card.equip_brand_id.Value) ?? card.equip_brand;
                break;
        }
        return entity;
    }

    private static ApplicationDBContext? NeedsCatalog(DbCommand command, CommandEventData eventData)
        => eventData.Context is ApplicationDBContext db
           && eventData.CommandSource == CommandSource.LinqQuery
           && command.CommandText.Contains("brand_id", StringComparison.OrdinalIgnoreCase)
           && !command.CommandText.Contains("-- " + RawReadTag, StringComparison.Ordinal)
            ? db : null;

    private static string? Name(DbContext? context, int brandId)
        => context is not ApplicationDBContext db ? null
            : (db.ReadCatalog?.Find(brandId) ?? ReadOne(db, brandId))?.displayedName;

    // 清单里没有（两条查询之间别人刚建的品牌，或读取没经过上面的预读）：主查询的读取器正开着，另开一条连接按编号读。
    // 生产上 NOLOCK 是为了读得到同一个请求里还没提交的新品牌，又不会被它锁住。
    private static Brand? ReadOne(ApplicationDBContext db, int brandId)
    {
        try
        {
            using var connection = BrandCatalog.NewConnection(db);
            if (connection == null) return null;
            connection.Open();
            using var command = BrandCatalog.Command(connection, null,
                "SELECT id, brand_type, brand_name, chinese_name, origin, staff_id, create_date, hidden FROM brand_list"
                + (db.Database.IsSqlServer() ? " WITH (NOLOCK)" : "") + " WHERE id = @id");
            var parameter = command.CreateParameter();
            parameter.ParameterName = "@id";
            parameter.Value = brandId;
            command.Parameters.Add(parameter);
            using var reader = command.ExecuteReader();
            return reader.Read() ? BrandCatalog.ReadBrand(reader) : null;
        }
        catch (DbException ex)
        {
            // 补读失败只是这一条显示库里原来的文字，不让整个查询失败
            Console.WriteLine("按编号补读品牌失败 id=" + brandId + " " + ex.Message);
            return null;
        }
    }
}
