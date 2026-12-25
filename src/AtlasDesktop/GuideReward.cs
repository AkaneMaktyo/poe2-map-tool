using System.Text.Json.Serialization;

namespace AtlasDesktop;

public sealed class GuideReward : ObservableModel
{
	private string _displayText = "";

	[JsonPropertyName("label")]
	public string Label { get; init; } = "";


	[JsonPropertyName("text")]
	public string Text { get; init; } = "";


	[JsonIgnore]
	public string DisplayText
	{
		get
		{
			return _displayText;
		}
		set
		{
			SetField(ref _displayText, value, "DisplayText");
		}
	}
}
