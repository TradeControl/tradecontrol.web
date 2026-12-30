using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace TradeControl.Web.Models;

[Table("tbTemplateSystem", Schema = "Web")]
public sealed class Web_tbTemplateSystem
{
    [Key, StringLength(64)]
    public string TemplateCode { get; set; } = string.Empty;

    [Required, StringLength(100)]
    public string DisplayName { get; set; } = string.Empty;

    [Required, StringLength(256)]
    public string Description { get; set; } = string.Empty;

    public int? TemplateId { get; set; }
}
