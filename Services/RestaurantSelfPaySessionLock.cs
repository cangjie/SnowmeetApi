using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;

namespace SnowmeetApi.Services;

// Separate from the order lock so the two can be held in a consistent order.
public static class RestaurantSelfPaySessionLock
{
    private static readonly SemaphoreSlim[] Gates = Enumerable.Range(0, 64).Select(_ => new SemaphoreSlim(1, 1)).ToArray();

    public static Task<T> Run<T>(ApplicationDBContext db, int id, Func<Task<T>> action) =>
        RunResource(db, (int)((uint)id % (uint)Gates.Length), "snowmeet:restaurant-self-pay:" + id, action);

    public static Task<T> RunByKey<T>(ApplicationDBContext db, string key, Func<Task<T>> action)
    {
        var k = key ?? "";
        var gateIndex = (int)((uint)StringComparer.Ordinal.GetHashCode(k) % (uint)Gates.Length);
        return RunResource(db, gateIndex, "snowmeet:" + k, action);
    }

    private static async Task<T> RunResource<T>(ApplicationDBContext db, int gateIndex, string resource, Func<Task<T>> action)
    {
        var gate = Gates[gateIndex];
        await gate.WaitAsync();
        bool opened = false, locked = false;
        try
        {
            await db.Database.OpenConnectionAsync(); opened = true;
            if (db.Database.IsSqlServer())
            {
                await db.Database.ExecuteSqlInterpolatedAsync($@"DECLARE @r int;
EXEC @r = sys.sp_getapplock @Resource={resource}, @LockMode='Exclusive', @LockOwner='Session', @LockTimeout=15000;
IF @r < 0 THROW 51010, N'餐饮收款操作繁忙，请稍后重试', 1;");
                locked = true;
            }
            return await action();
        }
        finally
        {
            try { if (locked) await db.Database.ExecuteSqlInterpolatedAsync($@"EXEC sys.sp_releaseapplock @Resource={resource}, @LockOwner='Session';"); }
            finally { if (opened) await db.Database.CloseConnectionAsync(); gate.Release(); }
        }
    }
}
