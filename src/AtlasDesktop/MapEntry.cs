using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AtlasDesktop;

public sealed class MapEntry
{
	[JsonPropertyName("name")]
	public string Name { get; init; } = "";


	[JsonPropertyName("layout")]
	public string Layout { get; init; } = "未评定";


	[JsonPropertyName("biomes")]
	public List<string> Biomes { get; init; } = new List<string>();


	[JsonPropertyName("boss")]
	public string Boss { get; init; } = "";


	[JsonPropertyName("hasSourceImage")]
	public bool HasSourceImage { get; init; }

	[JsonIgnore]
	public string BiomesText
	{
		get
		{
			if (Biomes.Count != 0)
			{
				return string.Join(" · ", Biomes);
			}
			return "未标注";
		}
	}

	[JsonIgnore]
	public string BossText
	{
		get
		{
			if (!string.IsNullOrWhiteSpace(Boss))
			{
				return Boss;
			}
			return "未标注";
		}
	}

	[JsonIgnore]
	public string ImageStatus
	{
		get
		{
			if (!HasSourceImage)
			{
				return "原站无";
			}
			return "原站有 · 未收录";
		}
	}
}
