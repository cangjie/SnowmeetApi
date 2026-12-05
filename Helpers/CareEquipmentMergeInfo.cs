namespace SnowmeetApi.Helpers
{
    /// <summary>
    /// 养护订单关联的装备被合并后，在读取订单时附带的合并提示与原/现装备摘要（只读，不入库）。
    /// 订单本身 care.member_equipment_id 仍保持原装备 id，仅展示目标装备的文本信息。
    /// </summary>
    public sealed class CareEquipmentMergeInfo
    {
        public int sourceEquipmentId { get; set; }
        public int targetEquipmentId { get; set; }
        public string? sourceEquipment { get; set; }
        public string? sourceBrand { get; set; }
        public string? sourceScale { get; set; }
        public string? sourceSerials { get; set; }
        public string? targetEquipment { get; set; }
        public string? targetBrand { get; set; }
        public string? targetScale { get; set; }
        public string? targetSerials { get; set; }
        public string? sourceSummary { get; set; }
        public string? targetSummary { get; set; }
    }
}
