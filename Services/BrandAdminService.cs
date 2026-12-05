using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using SnowmeetApi.Data;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;

namespace SnowmeetApi.Services;

/// <summary>品牌列表页上不能做的操作；消息直接给操作的人看。</summary>
public class BrandAdminException : Exception
{
    public BrandAdminException(string message) : base(message) { }
}

/// <summary>
/// 品牌列表页：查看、改名、隐藏、合并。改动和它的修改日志在同一个事务里，同一次操作的日志用同一个批次号（trace_id）。
/// 这里读品牌表和旧名字后在内存里比对：生产排序规则不分大小写、不计尾部空格，测试用的 SQLite 两样都分。
/// </summary>
public class BrandAdminService
{
    // brand_list 的英文名、中文名都是 varchar(50)
    private const int NameBytes = 50;
    private const string RenameScene = "品牌改名";
    private const string HiddenScene = "品牌隐藏设置";
    private const string MergeScene = "品牌合并";
    // 撤销合并的脚本和装备修改记录都按这两个值认合并日志
    private const string MergeMemo = "brand-merge";
    private const string NotFound = "品牌不存在，请刷新列表";

    private readonly ApplicationDBContext _db;

    public BrandAdminService(ApplicationDBContext db) { _db = db; }

    /// <summary>该类型的品牌，按英文名不分大小写排序。<paramref name="includeHidden"/> 为假时不含隐藏品牌。</summary>
    public async Task<List<BrandAdminRow>> ListAsync(string type, bool includeHidden)
    {
        string brandType = (type ?? "").Trim();
        var brands = (await _db.brand.AsNoTracking().ToListAsync())
            .Where(b => (b.brand_type ?? "").Trim() == brandType && (includeHidden || !b.hidden))
            .OrderBy(b => b.brand_name, StringComparer.OrdinalIgnoreCase).ThenBy(b => b.id)
            .ToList();
        return await RowsAsync(brands);
    }

    public async Task<BrandAdminRow> RenameAsync(int id, string brandName, string chineseName, int staffId)
    {
        string name = (brandName ?? "").Trim();
        string chinese = (chineseName ?? "").Trim();
        if (name.Length == 0) throw new BrandAdminException("请填写英文名");
        if (name.Contains('/') || chinese.Contains('/')) throw new BrandAdminException("英文名和中文名里不能有“/”");
        if (BrandMatchRules.ByteLength(name) > NameBytes || BrandMatchRules.ByteLength(chinese) > NameBytes)
            throw new BrandAdminException("名字太长（不超过 50 字节）");
        if (BrandMatchRules.IsPlaceholder(name)) throw new BrandAdminException("英文名不能是占位文字");

        await using var transaction = await _db.Database.BeginTransactionAsync();
        var brands = await _db.brand.AsNoTracking().ToListAsync();
        var brand = brands.FirstOrDefault(b => b.id == id) ?? throw new BrandAdminException(NotFound);
        if (brands.Any(b => b.id != id && SameType(b.brand_type, brand.brand_type) && SameName(b.brand_name, name)))
            throw new BrandAdminException("同类型里已经有这个英文名，请用合并");
        var aliases = await AliasesOfTypeAsync(brand.brand_type);
        // 现在的名字优先于旧名字：自己现在的名字就算另被记成别人的旧名字，也不挡「只改大小写或中文名」
        if (!SameName(brand.brand_name, name))
        {
            var taken = aliases.FirstOrDefault(a => a.brand_id != id && SameName(a.alias_name, name));
            if (taken != null)
                throw new BrandAdminException($"这是「{brands.FirstOrDefault(b => b.id == taken.brand_id)?.displayedName}」用过的名字，不能改成它");
        }

        string oldName = brand.brand_name;
        string oldChinese = brand.chinese_name ?? "";
        bool englishChanged = !string.Equals(oldName, name, StringComparison.Ordinal);
        bool chineseChanged = !string.Equals(oldChinese, chinese, StringComparison.Ordinal);
        if (englishChanged || chineseChanged)
        {
            long batch = NewBatch();
            var logs = new List<CoreDataModLog>();
            void Log(string table, string field, int key, string previous, string current)
                => logs.Add(NewLog(table, field, key, RenameScene, batch, staffId, previous, current, null));

            // 英文名是主键的一部分，实体改不了，直接按编号更新
            await _db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE brand_list SET brand_name = {name}, chinese_name = {chinese} WHERE id = {id}");
            if (englishChanged) Log("brand_list", "brand_name", id, oldName, name);
            if (chineseChanged) Log("brand_list", "chinese_name", id, oldChinese, chinese);

            // 只改大小写、首尾空格不算换了名字，不记旧名字
            if (!SameName(oldName, name))
            {
                // 改回自己的旧名字：它又是现在的名字了
                foreach (var own in aliases.Where(a => a.brand_id == id && SameName(a.alias_name, name)).ToList())
                {
                    await DeleteAliasAsync(own);
                    aliases.Remove(own);
                    Log("brand_alias", "delete", own.id, JsonSerializer.Serialize(own), null);
                }
                await KeepOldNameAsync(aliases, brand.brand_type, oldName, id, staffId, Log);
            }

            if (englishChanged)
            {
                foreach (var series in await SeriesOfAsync(brand.brand_type, oldName))
                {
                    if (string.Equals(series.brand_name, name, StringComparison.Ordinal)) continue;
                    await RenameSeriesAsync(series.id, name);
                    Log("brand_series", "brand_name", series.id, series.brand_name, name);
                }
            }

            _db.coreDataModLog.AddRange(logs);
            await _db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        return await RowAsync(id);
    }

    public async Task<BrandAdminRow> SetHiddenAsync(int id, bool hidden, int staffId)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        var brand = (await _db.brand.Where(b => b.id == id).AsNoTracking().ToListAsync()).FirstOrDefault()
            ?? throw new BrandAdminException(NotFound);
        if (brand.hidden != hidden)
        {
            await _db.brand.Where(b => b.id == id).ExecuteUpdateAsync(s => s.SetProperty(b => b.hidden, hidden));
            _db.coreDataModLog.Add(NewLog("brand_list", "hidden", id, HiddenScene, NewBatch(), staffId,
                brand.hidden.ToString(), hidden.ToString(), null));
            await _db.SaveChangesAsync();
        }
        await transaction.CommitAsync();
        return await RowAsync(id);
    }

    // ---------- 合并 ----------

    public async Task<BrandMergePreview> PreviewMergeAsync(int fromId, int toId)
    {
        var (from, to) = await MergePairAsync(fromId, toId);
        var targets = await MergeTargetsAsync(fromId);
        return new BrandMergePreview
        {
            fromId = from.id, fromName = from.displayedName, toId = to.id, toName = to.displayedName,
            careCount = targets.Cares.Count, equipmentCount = targets.Equipments.Count, cardCount = targets.Cards.Count,
            hidesAfterMerge = !from.hidden && to.hidden
        };
    }

    /// <summary>
    /// 把写错的品牌 from 合并到 to：记录改指 to，from 的名字成为 to 的旧名字，from 从品牌表删除。
    /// 记录的文字栏和更新时间不动。全部写进修改日志，只靠日志就能撤销（撤销脚本按批次号读它）。
    /// </summary>
    public async Task<BrandMergeResult> MergeAsync(int fromId, int toId, int staffId)
    {
        await using var transaction = await _db.Database.BeginTransactionAsync();
        var (from, to) = await MergePairAsync(fromId, toId);
        var aliases = await AliasesOfTypeAsync(from.brand_type);
        // 要在动旧名字和品牌表之前算：没有编号的记录按现在的清单认
        var targets = await MergeTargetsAsync(fromId);

        long batch = NewBatch();
        var logs = new List<CoreDataModLog>();
        void Log(string table, string field, int key, string previous, string current)
            => logs.Add(NewLog(table, field, key, MergeScene, batch, staffId, previous, current, MergeMemo));

        // 记录只改编号列，不能走实体保存：保存入口按品牌名定编号。原来是什么就按什么条件改，改到的条数对不上说明中途有人动过
        await RepointAsync(targets.Cares, fromId,
            ids => _db.care.Where(c => ids.Contains(c.id) && c.brand_id == fromId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.brand_id, (int?)toId)),
            ids => _db.care.Where(c => ids.Contains(c.id) && c.brand_id == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.brand_id, (int?)toId)));
        await RepointAsync(targets.Equipments, fromId,
            ids => _db.memberEquipment.Where(e => ids.Contains(e.id) && e.brand_id == fromId)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.brand_id, (int?)toId)),
            ids => _db.memberEquipment.Where(e => ids.Contains(e.id) && e.brand_id == null)
                .ExecuteUpdateAsync(s => s.SetProperty(e => e.brand_id, (int?)toId)));
        await RepointAsync(targets.Cards, fromId,
            ids => _db.punchCard.Where(c => ids.Contains(c.id) && c.equip_brand_id == fromId)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.equip_brand_id, (int?)toId)),
            ids => _db.punchCard.Where(c => ids.Contains(c.id) && c.equip_brand_id == null)
                .ExecuteUpdateAsync(s => s.SetProperty(c => c.equip_brand_id, (int?)toId)));
        foreach (var row in targets.Cares)
            Log("care", "brand_id", row.Id, row.BrandId?.ToString(), toId.ToString());
        foreach (var row in targets.Equipments)
        {
            Log("member_equipment", "brand_id", row.Id, row.BrandId?.ToString(), toId.ToString());
            // 装备修改记录页显示的是这一条：原来看到的名字 → 现在的名字
            Log("member_equipment", "brand", row.Id, row.BrandId == null ? row.Text : from.displayedName, to.displayedName);
        }
        foreach (var row in targets.Cards)
            Log("punch_card", "equip_brand_id", row.Id, row.BrandId?.ToString(), toId.ToString());

        // from 的旧名字改归 to；和 to 现在的名字一样的那种不用留
        foreach (var alias in aliases.Where(a => a.brand_id == fromId).ToList())
        {
            if (SameName(alias.alias_name, to.brand_name))
            {
                await DeleteAliasAsync(alias);
                aliases.Remove(alias);
                Log("brand_alias", "delete", alias.id, JsonSerializer.Serialize(alias), null);
            }
            else
            {
                await _db.brandAlias.Where(a => a.id == alias.id).ExecuteUpdateAsync(s => s.SetProperty(a => a.brand_id, toId));
                alias.brand_id = toId;
                Log("brand_alias", "brand_id", alias.id, fromId.ToString(), toId.ToString());
            }
        }
        // 两个英文名只差大小写、空格时：不记旧名字，型号系列本来就是同一批，动了反而会把 to 的当重复删掉
        if (!SameName(from.brand_name, to.brand_name))
        {
            await KeepOldNameAsync(aliases, to.brand_type, from.brand_name, toId, staffId, Log);
            await MergeSeriesAsync(from, to, Log);
        }

        string removed = JsonSerializer.Serialize(new
        {
            from.id, from.brand_type, from.brand_name, from.chinese_name, from.origin, from.hidden, from.staff_id, from.create_date
        });
        if (await _db.brand.Where(b => b.id == fromId).ExecuteDeleteAsync() != 1) throw new BrandAdminException(NotFound);
        Log("brand_list", "delete", fromId, removed, toId.ToString());

        _db.coreDataModLog.AddRange(logs);
        await _db.SaveChangesAsync();
        await transaction.CommitAsync();
        return new BrandMergeResult
        {
            batch = batch,
            careCount = targets.Cares.Count, equipmentCount = targets.Equipments.Count, cardCount = targets.Cards.Count
        };
    }

    private async Task<(Brand From, Brand To)> MergePairAsync(int fromId, int toId)
    {
        if (fromId == toId) throw new BrandAdminException("不能合并到它自己");
        var brands = await _db.brand.AsNoTracking().ToListAsync();
        var from = brands.FirstOrDefault(b => b.id == fromId) ?? throw new BrandAdminException(NotFound);
        var to = brands.FirstOrDefault(b => b.id == toId) ?? throw new BrandAdminException(NotFound);
        if (!SameType(from.brand_type, to.brand_type)) throw new BrandAdminException("只能合并同一类型的品牌");
        return (from, to);
    }

    /// <summary>一条要改指的记录：库里原样的装备类型、品牌文字、品牌编号。</summary>
    private sealed record Target(int Id, string Type, string Text, int? BrandId);

    private sealed record MergeTargets(List<Target> Cares, List<Target> Equipments, List<Target> Cards);

    /// <summary>
    /// 合并 fromId 要改指的记录（含作废、测试的）：编号指着它的，加上还没有编号、但文字认出来是它的。
    /// 预览和合并用同一份算法，条数才对得上。
    /// </summary>
    private async Task<MergeTargets> MergeTargetsAsync(int fromId)
    {
        var catalog = await BrandCatalog.LoadAsync(_db);
        List<Target> Pick(List<Target> rows)
            => rows.Where(r => r.BrandId == fromId || catalog.Resolve(r.Type, r.Text)?.id == fromId).OrderBy(r => r.Id).ToList();
        // 取库里原样的两个字段，不为它们按编号填名字
        var cares = await _db.care.TagWith(BrandNameFillInterceptor.RawReadTag)
            .Where(c => c.brand_id == fromId || (c.brand_id == null && c.brand != null))
            .Select(c => new Target(c.id, c.equipment, c.brand, c.brand_id)).ToListAsync();
        var equipments = await _db.memberEquipment.TagWith(BrandNameFillInterceptor.RawReadTag)
            .Where(e => e.brand_id == fromId || (e.brand_id == null && e.brand != null))
            .Select(e => new Target(e.id, e.equipment, e.brand, e.brand_id)).ToListAsync();
        var cards = await _db.punchCard.TagWith(BrandNameFillInterceptor.RawReadTag)
            .Where(c => c.equip_brand_id == fromId || (c.equip_brand_id == null && c.equip_brand != null))
            .Select(c => new Target(c.id, c.equip_type, c.equip_brand, c.equip_brand_id)).ToListAsync();
        return new MergeTargets(Pick(cares), Pick(equipments), Pick(cards));
    }

    private static async Task RepointAsync(List<Target> rows, int fromId,
        Func<List<int>, Task<int>> updatePointing, Func<List<int>, Task<int>> updateEmpty)
    {
        var pointing = rows.Where(r => r.BrandId == fromId).Select(r => r.Id).ToList();
        var empty = rows.Where(r => r.BrandId == null).Select(r => r.Id).ToList();
        if ((pointing.Count > 0 && await updatePointing(pointing) != pointing.Count)
            || (empty.Count > 0 && await updateEmpty(empty) != empty.Count))
            throw new BrandAdminException("记录刚有变动，请重新合并");
    }

    /// <summary>型号系列表按品牌名记：from 的行改到 to 名下，to 已经有的同名型号删掉。</summary>
    private async Task MergeSeriesAsync(Brand from, Brand to, Action<string, string, int, string, string> log)
    {
        var names = new HashSet<string>(
            (await SeriesOfAsync(to.brand_type, to.brand_name)).Select(s => (s.serial_name ?? "").Trim(' ')),
            StringComparer.OrdinalIgnoreCase);
        foreach (var series in await SeriesOfAsync(from.brand_type, from.brand_name))
        {
            if (names.Add((series.serial_name ?? "").Trim(' ')))
            {
                await RenameSeriesAsync(series.id, to.brand_name);
                log("brand_series", "brand_name", series.id, series.brand_name, to.brand_name);
            }
            else
            {
                await _db.series.Where(s => s.id == series.id).ExecuteDeleteAsync();
                log("brand_series", "delete", series.id, JsonSerializer.Serialize(series), null);
            }
        }
    }

    // ---------- 旧名字和型号系列 ----------

    private static bool SameType(string a, string b) => (a ?? "").Trim() == (b ?? "").Trim();

    private static bool SameName(string a, string b)
        => string.Equals((a ?? "").Trim(' '), (b ?? "").Trim(' '), StringComparison.OrdinalIgnoreCase);

    private async Task<List<BrandAlias>> AliasesOfTypeAsync(string type)
        => (await _db.brandAlias.AsNoTracking().OrderBy(a => a.id).ToListAsync())
            .Where(a => SameType(a.brand_type, type)).ToList();

    private Task<int> DeleteAliasAsync(BrandAlias alias)
        => _db.brandAlias.Where(a => a.id == alias.id).ExecuteDeleteAsync();

    /// <summary>把品牌不再用的名字记成它的旧名字。这个名字已经有一行时改归它，同一类型里一个旧名字只能有一行。</summary>
    private async Task KeepOldNameAsync(List<BrandAlias> aliases, string type, string oldName, int brandId, int staffId,
        Action<string, string, int, string, string> log)
    {
        var existing = aliases.FirstOrDefault(a => SameName(a.alias_name, oldName));
        if (existing != null)
        {
            if (existing.brand_id == brandId) return;
            await _db.brandAlias.Where(a => a.id == existing.id).ExecuteUpdateAsync(s => s.SetProperty(a => a.brand_id, brandId));
            log("brand_alias", "brand_id", existing.id, existing.brand_id.ToString(), brandId.ToString());
            return;
        }
        var alias = new BrandAlias { brand_type = type.Trim(), alias_name = oldName.Trim(' '), brand_id = brandId, staff_id = staffId };
        _db.brandAlias.Add(alias);
        await _db.SaveChangesAsync();
        aliases.Add(alias);
        log("brand_alias", "create", alias.id, null, JsonSerializer.Serialize(alias));
    }

    private async Task<List<Series>> SeriesOfAsync(string type, string brandName)
        => (await _db.series.AsNoTracking().OrderBy(s => s.id).ToListAsync())
            .Where(s => SameType(s.type, type) && SameName(s.brand_name, brandName)).ToList();

    private Task<int> RenameSeriesAsync(int id, string brandName)
        => _db.series.Where(s => s.id == id).ExecuteUpdateAsync(s => s.SetProperty(x => x.brand_name, brandName));

    // ---------- 日志 ----------

    private static long NewBatch() => long.Parse(DateTime.Now.ToString("yyyyMMddHHmmssfff"));

    private static CoreDataModLog NewLog(string table, string field, int key, string scene, long batch, int staffId,
        string previous, string current, string memo)
    {
        var log = CoreDataModLog.CreateManualLog(table, field, key, scene, null, staffId, previous, current, memo);
        log.trace_id = batch;
        return log;
    }

    // ---------- 列表行 ----------

    private async Task<BrandAdminRow> RowAsync(int id)
        => (await RowsAsync(await _db.brand.Where(b => b.id == id).AsNoTracking().ToListAsync())).Single();

    private async Task<List<BrandAdminRow>> RowsAsync(List<Brand> brands)
    {
        if (brands.Count == 0) return new List<BrandAdminRow>();
        var aliases = (await _db.brandAlias.AsNoTracking().OrderBy(a => a.id).ToListAsync()).ToLookup(a => a.brand_id);
        // 引用数只算看得到的记录：作废、取消的不算，测试订单和没生效订单上的养护记录不算
        var careCounts = await _db.care
            .Where(c => c.brand_id != null && c.valid == 1 && !c.is_cancel
                && (c.order_id == null || _db.order.Any(o => o.id == c.order_id && o.valid == 1 && o.is_test == 0)))
            .GroupBy(c => c.brand_id.Value)
            .Select(g => new { brandId = g.Key, count = g.Count() })
            .ToDictionaryAsync(x => x.brandId, x => x.count);
        var equipmentCounts = await _db.memberEquipment
            .Where(e => e.brand_id != null && e.valid == 1 && e.is_merge == 0 && e.merge_id == null)
            .GroupBy(e => e.brand_id.Value)
            .Select(g => new { brandId = g.Key, count = g.Count() })
            .ToDictionaryAsync(x => x.brandId, x => x.count);
        return brands.Select(b => new BrandAdminRow
        {
            id = b.id,
            brand_type = b.brand_type,
            brand_name = b.brand_name,
            chinese_name = b.chinese_name,
            displayedName = b.displayedName,
            hidden = b.hidden,
            aliases = aliases[b.id].Select(a => a.alias_name).ToList(),
            careCount = careCounts.GetValueOrDefault(b.id),
            equipmentCount = equipmentCounts.GetValueOrDefault(b.id)
        }).ToList();
    }
}
