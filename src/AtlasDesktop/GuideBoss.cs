using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AtlasDesktop;

public sealed class GuideBoss : ObservableModel
{
	private string _displayName = "";

	[JsonPropertyName("id")]
	public string Id { get; init; } = "";


	[JsonPropertyName("name")]
	public string Name { get; init; } = "";


	[JsonIgnore]
	public string DisplayName
	{
		get
		{
			return _displayName;
		}
		set
		{
			SetField(ref _displayName, value, "DisplayName");
		}
	}

	[JsonPropertyName("damageTypes")]
	public List<string> DamageTypes { get; init; } = new List<string>();


	[JsonPropertyName("damageLabels")]
	public List<string> DamageLabels { get; init; } = new List<string>();


	[JsonIgnore]
	public string DamageText => string.Join(" · ", DamageTypes.Select((string type) => type.ToLowerInvariant() switch
	{
		"physical" => "物理", 
		"fire" => "火焰", 
		"cold" => "冰冷", 
		"lightning" => "闪电", 
		"chaos" => "混沌", 
		_ => type, 
	}).Distinct());

	[JsonIgnore]
	public string PreparationText
	{
		get
		{
			string[] array = (from match in DamageLabels.SelectMany((string label) => Regex.Matches(label, "準備(?<type>[^·\\x22]+)抗性"))
				select match.Groups["type"].Value.Trim() into value
				where value.Length > 0
				select value).Distinct().ToArray();
			if (array.Length != 0)
			{
				return "准备" + string.Join("、", array) + "抗性";
			}
			return "";
		}
	}
}
