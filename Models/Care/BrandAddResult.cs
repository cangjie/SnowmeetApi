using System.Collections.Generic;

namespace SnowmeetApi.Models
{
    /// <summary>开单页、装备页手动输入品牌的结果。</summary>
    public class BrandAddResult
    {
        /// <summary>这次输入认到或新建的品牌。</summary>
        public Brand used { get; set; }
        /// <summary>输入的是这个品牌的旧名字时带上输入值，页面据此提示；其他情况为 null。</summary>
        public string aliasName { get; set; }
        /// <summary>选品牌用的列表：该类型不隐藏的品牌，加上这次用上的隐藏品牌。</summary>
        public List<Brand> brands { get; set; }
    }
}
