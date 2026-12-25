using System.Collections.Generic;
using System.Text.Json.Serialization;

namespace AtlasDesktop;

public sealed class GuideTask : ObservableModel
{
	private bool _isComplete;

	private bool _isCurrent;

	private bool _isNoteOpen;

	private string _note = "";

	private string _displayTitle = "";

	private string _displayObjective = "";

	private string _displayNotice = "";

	private List<string> _displayTips = new List<string>();

	[JsonPropertyName("number")]
	public int Number { get; init; }

	[JsonPropertyName("title")]
	public string Title { get; init; } = "";


	[JsonIgnore]
	public string DisplayTitle
	{
		get
		{
			return _displayTitle;
		}
		set
		{
			SetField(ref _displayTitle, value, "DisplayTitle");
		}
	}

	[JsonPropertyName("mapFile")]
	public string? MapFile { get; init; }

	[JsonPropertyName("objective")]
	public string Objective { get; init; } = "";


	[JsonIgnore]
	public string DisplayObjective
	{
		get
		{
			return _displayObjective;
		}
		set
		{
			SetField(ref _displayObjective, value, "DisplayObjective");
		}
	}

	[JsonPropertyName("notice")]
	public string Notice { get; init; } = "";


	[JsonIgnore]
	public string DisplayNotice
	{
		get
		{
			return _displayNotice;
		}
		set
		{
			SetField(ref _displayNotice, value, "DisplayNotice");
		}
	}

	[JsonPropertyName("rewards")]
	public List<GuideReward> Rewards { get; init; } = new List<GuideReward>();


	[JsonPropertyName("tips")]
	public List<string> Tips { get; init; } = new List<string>();


	[JsonIgnore]
	public List<string> DisplayTips
	{
		get
		{
			return _displayTips;
		}
		set
		{
			SetField(ref _displayTips, value, "DisplayTips");
		}
	}

	[JsonPropertyName("bosses")]
	public List<GuideBoss> Bosses { get; init; } = new List<GuideBoss>();


	[JsonIgnore]
	public bool IsComplete
	{
		get
		{
			return _isComplete;
		}
		set
		{
			SetField(ref _isComplete, value, "IsComplete");
		}
	}

	[JsonIgnore]
	public bool IsCurrent
	{
		get
		{
			return _isCurrent;
		}
		set
		{
			SetField(ref _isCurrent, value, "IsCurrent");
		}
	}

	[JsonIgnore]
	public bool IsNoteOpen
	{
		get
		{
			return _isNoteOpen;
		}
		set
		{
			if (SetField(ref _isNoteOpen, value, "IsNoteOpen"))
			{
				OnPropertyChanged("NoteButtonText");
			}
		}
	}

	[JsonIgnore]
	public string Note
	{
		get
		{
			return _note;
		}
		set
		{
			if (SetField(ref _note, value ?? "", "Note"))
			{
				OnPropertyChanged("HasNote");
				OnPropertyChanged("NoteButtonText");
			}
		}
	}

	[JsonIgnore]
	public bool HasNotice => !string.IsNullOrWhiteSpace(Notice);

	[JsonIgnore]
	public bool HasRewards => Rewards.Count > 0;

	[JsonIgnore]
	public bool HasTips => Tips.Count > 0;

	[JsonIgnore]
	public bool HasBosses => Bosses.Count > 0;

	[JsonIgnore]
	public bool HasNote => !string.IsNullOrWhiteSpace(Note);

	[JsonIgnore]
	public bool HasObjective => !string.IsNullOrWhiteSpace(Objective);

	[JsonIgnore]
	public string NoteButtonText
	{
		get
		{
			if (!IsNoteOpen)
			{
				if (!HasNote)
				{
					return "备注";
				}
				return "备注 · 已写";
			}
			return "收起";
		}
	}
}
