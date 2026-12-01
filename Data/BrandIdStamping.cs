using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using SnowmeetApi.Helpers;
using SnowmeetApi.Models;
using SnowmeetApi.Services;

namespace SnowmeetApi.Data;

/// <summary>
/// 保存前按品牌名定品牌编号（设计五之 3）。只处理新增的、或改过装备类型 / 品牌文字 / 品牌编号的养护记录、顾客装备、季卡；
/// 客户端带来的编号不看。认得出（现名或旧名字）就只存编号、文字留空；认不出先建品牌；
/// 没填、占位、不是单双板、建不了就照原文存。没换品牌的，库里两个字段原样不动。
/// 认不出、没有编号的老记录只要店员没改品牌（比如只改了装备类型），照原文留着，不建品牌；
/// 装备列表从养护单照抄这样的文字时也一样。
/// </summary>
internal static class BrandIdStamping
{
    internal static BrandStampPlan Apply(ApplicationDBContext db)
    {
        var records = Candidates(db);
        if (records.Count == 0) return BrandStampPlan.Nothing;
        var catalog = BrandCatalog.Load(db);
        Attach(records, CareRows(db, records)?.ToList(), EquipmentRows(db, records)?.ToList(), CardRows(db, records)?.ToList());
        var plan = new BrandStampPlan(records, catalog);
        try
        {
            foreach (var record in records)
                if (record.Settle(catalog) is { } name)
                    record.Created(BrandWriter.FindOrCreate(db, catalog, record.NewType!, name.English, name.Chinese, db.BrandStaffId));
        }
        catch
        {
            plan.Complete(false);
            throw;
        }
        return plan;
    }

    internal static async Task<BrandStampPlan> ApplyAsync(ApplicationDBContext db, CancellationToken ct)
    {
        var records = Candidates(db);
        if (records.Count == 0) return BrandStampPlan.Nothing;
        var catalog = await BrandCatalog.LoadAsync(db, ct);
        Attach(records,
            CareRows(db, records) is { } cares ? await cares.ToListAsync(ct) : null,
            EquipmentRows(db, records) is { } equipments ? await equipments.ToListAsync(ct) : null,
            CardRows(db, records) is { } cards ? await cards.ToListAsync(ct) : null);
        var plan = new BrandStampPlan(records, catalog);
        try
        {
            foreach (var record in records)
                if (record.Settle(catalog) is { } name)
                    record.Created(await BrandWriter.FindOrCreateAsync(db, catalog, record.NewType!, name.English, name.Chinese, db.BrandStaffId, ct));
        }
        catch
        {
            plan.Complete(false);
            throw;
        }
        return plan;
    }

    private static List<BrandRecord> Candidates(ApplicationDBContext db)
    {
        var records = new List<BrandRecord>();
        foreach (var entry in db.ChangeTracker.Entries())
        {
            if (entry.State != EntityState.Added && entry.State != EntityState.Modified) continue;
            // 三张表的列名和品牌文字长度不一样（care varchar(50)、member_equipment nvarchar(100)、punch_card varchar(32)）
            BrandRecord? record = entry.Entity switch
            {
                Care => new BrandRecord(entry, nameof(Care.equipment), nameof(Care.brand), nameof(Care.brand_id),
                    s => BrandMatchRules.Truncate(s, 50)),
                MemberEquipment equipment => new BrandRecord(entry, nameof(MemberEquipment.equipment), nameof(MemberEquipment.brand), nameof(MemberEquipment.brand_id),
                    s => CutCharacters(s, 100), equipment.carriedUnknownBrand),
                PunchCard => new BrandRecord(entry, nameof(PunchCard.equip_type), nameof(PunchCard.equip_brand), nameof(PunchCard.equip_brand_id),
                    s => BrandMatchRules.Truncate(s, 32)),
                _ => null
            };
            if (record != null && record.Touched) records.Add(record);
        }
        return records;
    }

    // 改过的记录要知道库里原来的样子。跟踪器里的「原值」靠不住：详情页回传整个对象时，原值就是回传值。
    // 这几条查询打了标记，读出来是库里原样的两个字段（不按编号填名字，也不为此读品牌表）。
    private static IQueryable<StoredBrand>? CareRows(ApplicationDBContext db, List<BrandRecord> records)
    {
        var ids = ModifiedIds<Care>(records);
        return ids.Count == 0 ? null : db.care.TagWith(BrandNameFillInterceptor.RawReadTag).Where(c => ids.Contains(c.id))
            .Select(c => new StoredBrand { Id = c.id, Type = c.equipment, Text = c.brand, BrandId = c.brand_id });
    }

    private static IQueryable<StoredBrand>? EquipmentRows(ApplicationDBContext db, List<BrandRecord> records)
    {
        var ids = ModifiedIds<MemberEquipment>(records);
        return ids.Count == 0 ? null : db.memberEquipment.TagWith(BrandNameFillInterceptor.RawReadTag).Where(e => ids.Contains(e.id))
            .Select(e => new StoredBrand { Id = e.id, Type = e.equipment, Text = e.brand, BrandId = e.brand_id });
    }

    private static IQueryable<StoredBrand>? CardRows(ApplicationDBContext db, List<BrandRecord> records)
    {
        var ids = ModifiedIds<PunchCard>(records);
        return ids.Count == 0 ? null : db.punchCard.TagWith(BrandNameFillInterceptor.RawReadTag).Where(c => ids.Contains(c.id))
            .Select(c => new StoredBrand { Id = c.id, Type = c.equip_type, Text = c.equip_brand, BrandId = c.equip_brand_id });
    }

    private static List<int> ModifiedIds<T>(List<BrandRecord> records)
        => records.Where(r => r.Entry.Entity is T && r.State == EntityState.Modified).Select(r => r.Key).ToList();

    private static void Attach(List<BrandRecord> records, List<StoredBrand>? cares, List<StoredBrand>? equipments, List<StoredBrand>? cards)
    {
        foreach (var record in records.Where(r => r.State == EntityState.Modified))
        {
            var rows = record.Entry.Entity switch { Care => cares, MemberEquipment => equipments, _ => cards };
            record.Stored = rows?.FirstOrDefault(row => row.Id == record.Key);
        }
    }

    // nvarchar(100) 按字数算，不把一个生僻字从中间切开
    private static string? CutCharacters(string? value, int max)
    {
        if (value == null || value.Length <= max) return value;
        return value.Substring(0, char.IsHighSurrogate(value[max - 1]) ? max - 1 : max);
    }
}

/// <summary>库里原样的装备类型、品牌文字、品牌编号。</summary>
internal sealed class StoredBrand
{
    public int Id { get; init; }
    public string? Type { get; init; }
    public string? Text { get; init; }
    public int? BrandId { get; init; }
}

/// <summary>一条要认品牌的记录：保存前内存里的样子、这次要写进库的两个值。</summary>
internal sealed class BrandRecord
{
    private readonly PropertyEntry _type, _text, _id;
    private readonly Func<string?, string?> _cut;
    private readonly string? _carriedUnknown;
    private readonly (object? Current, object? Original, bool Modified) _textBefore, _idBefore;

    public BrandRecord(EntityEntry entry, string typeColumn, string textColumn, string idColumn, Func<string?, string?> cut,
        string? carriedUnknown = null)
    {
        Entry = entry;
        _carriedUnknown = carriedUnknown;
        State = entry.State;
        _type = entry.Property(typeColumn);
        _text = entry.Property(textColumn);
        _id = entry.Property(idColumn);
        _cut = cut;
        _textBefore = Snapshot(_text);
        _idBefore = Snapshot(_id);
    }

    public EntityEntry Entry { get; }
    /// <summary>保存前的状态。</summary>
    public EntityState State { get; }
    public int Key => (int)Entry.Property("id").CurrentValue!;
    public bool Touched => State == EntityState.Added || _type.IsModified || _text.IsModified || _id.IsModified;
    public StoredBrand? Stored { get; set; }

    public string? NewType { get; private set; }
    private string? _newText;
    private string? _finalText;
    private int? _finalId;

    /// <summary>定下要写库的品牌文字和编号。要先建品牌时返回拆好的中英文名，建完调 <see cref="Created"/>。</summary>
    public (string English, string Chinese)? Settle(BrandCatalog catalog)
    {
        // 库里查不到原样（新增的）就全按传来的算
        string? shownBefore = Stored == null ? null : catalog.Display(Stored.BrandId, Stored.Text);
        NewType = Stored == null || _type.IsModified ? (string?)_type.CurrentValue : Stored.Type;
        // 文字列没动时用原来「显示的名字」：只存编号的记录库里文字是空的，拿它会在只改类型时把品牌清掉
        _newText = Stored == null || _text.IsModified ? (string?)_text.CurrentValue : shownBefore;

        if (Stored != null && (NewType ?? "").Trim(' ') == (Stored.Type ?? "").Trim(' ')
            && catalog.SameBrand(NewType, shownBefore, _newText))
        {
            KeepStored(Stored);
            return null;
        }
        if (string.IsNullOrEmpty(_newText?.Trim(' '))) return Write(_newText, null);
        if (BrandMatchRules.IsPlaceholder(_newText) || !BrandMatchRules.IsSkiType(NewType)) return Write(_cut(_newText), null);
        if (catalog.Resolve(NewType, _newText) is { } known) return Write(null, known.id);
        // 走到这里新类型下认不出。下面两种是店员没改品牌，不能替他建（建了会把品牌表里删掉的名字又建回来）
        if (Stored != null && Stored.BrandId == null && catalog.Resolve(Stored.Type, Stored.Text) == null
            && catalog.SameBrand(Stored.Type, Stored.Text, _newText))
        {
            KeepStored(Stored);
            return null;
        }
        if (_carriedUnknown != null && catalog.SameBrand(NewType, _carriedUnknown, _newText)) return Write(_cut(_newText), null);
        if (BrandMatchRules.SplitForCreate(_newText) is { } name) return name;
        return Write(_cut(_newText), null);
    }

    public void Created(Brand? brand)
    {
        if (brand != null) Write(null, brand.id);
        else Write(_cut(_newText), null);
    }

    /// <summary>保存成功：内存里换成显示名和最终编号，已经是未修改状态的不能因此又算改过。</summary>
    public void ShowSaved(BrandCatalog catalog)
    {
        bool clean = Entry.State == EntityState.Unchanged;
        Show(_id, _finalId, clean);
        Show(_text, catalog.Display(_finalId, _finalText), clean);
    }

    /// <summary>保存失败：内存里的值和修改标记恢复成处理前，调用方改完别处再存一次时品牌还在。</summary>
    public void Restore()
    {
        Restore(_text, _textBefore);
        Restore(_id, _idBefore);
    }

    private (string English, string Chinese)? Write(string? text, int? brandId)
    {
        _finalText = text;
        _finalId = brandId;
        Set(_text, text);
        Set(_id, brandId);
        return null;
    }

    private void Set(PropertyEntry property, object? value)
    {
        property.CurrentValue = value;
        // 传回来的值可能和跟踪器里的原值一样、和库里的不一样，要明确标成改过
        if (State == EntityState.Modified) property.IsModified = true;
    }

    // 没换品牌：两个字段设回库里原样并取消修改标记，这次保存不碰它们
    private void KeepStored(StoredBrand stored)
    {
        _finalText = stored.Text;
        _finalId = stored.BrandId;
        Reset(_text, stored.Text);
        Reset(_id, stored.BrandId);
    }

    private static void Reset(PropertyEntry property, object? value)
    {
        property.OriginalValue = value;
        property.CurrentValue = value;
        property.IsModified = false;
    }

    private static void Show(PropertyEntry property, object? value, bool clean)
    {
        property.CurrentValue = value;
        if (!clean) return;
        property.OriginalValue = value;
        property.IsModified = false;
    }

    private static (object?, object?, bool) Snapshot(PropertyEntry property)
        => (property.CurrentValue, property.OriginalValue, property.IsModified);

    private void Restore(PropertyEntry property, (object? Current, object? Original, bool Modified) before)
    {
        if (State == EntityState.Modified) property.OriginalValue = before.Original;
        property.CurrentValue = before.Current;
        if (State == EntityState.Modified) property.IsModified = before.Modified;
    }
}

/// <summary>一次保存里认过品牌的记录。保存完（不论成败）调一次 <see cref="Complete"/>。</summary>
internal sealed class BrandStampPlan
{
    internal static readonly BrandStampPlan Nothing = new(new List<BrandRecord>(), null);

    private readonly List<BrandRecord> _records;
    private readonly BrandCatalog? _catalog;

    internal BrandStampPlan(List<BrandRecord> records, BrandCatalog? catalog)
    {
        _records = records;
        _catalog = catalog;
    }

    public void Complete(bool saved)
    {
        foreach (var record in _records)
        {
            if (saved) record.ShowSaved(_catalog!);
            else record.Restore();
        }
    }
}
