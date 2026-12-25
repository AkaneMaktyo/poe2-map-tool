using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AtlasDesktop;

public sealed class ChapterData : ObservableModel
{
	private string _displaySubtitle = "";

	[JsonPropertyName("number")]
	public int Number { get; init; }

	[JsonPropertyName("title")]
	public string Title { get; init; } = "";


	[JsonPropertyName("subtitle")]
	public string Subtitle { get; init; } = "";


	[JsonIgnore]
	public string DisplaySubtitle
	{
		get
		{
			return _displaySubtitle;
		}
		set
		{
			SetField(ref _displaySubtitle, value, "DisplaySubtitle");
		}
	}

	[JsonPropertyName("mapFile")]
	public string? MapFile { get; init; }

	[JsonPropertyName("tasks")]
	public List<GuideTask> Tasks { get; init; } = new List<GuideTask>();

}
