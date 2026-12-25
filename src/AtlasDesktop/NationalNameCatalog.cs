using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AtlasDesktop;

public sealed class NationalNameCatalog
{
	private sealed class NationalNameFile
	{
		[JsonPropertyName("version")]
		public string Version { get; init; } = "";


		[JsonPropertyName("source")]
		public string Source { get; init; } = "";


		[JsonPropertyName("chapterSubtitles")]
		public Dictionary<string, string> ChapterSubtitles { get; init; } = new Dictionary<string, string>();


		[JsonPropertyName("titles")]
		public Dictionary<string, string> Titles { get; init; } = new Dictionary<string, string>();


		[JsonPropertyName("markers")]
		public Dictionary<string, string> Markers { get; init; } = new Dictionary<string, string>();


		[JsonPropertyName("names")]
		public Dictionary<string, string> Names { get; init; } = new Dictionary<string, string>();

	}

	private static readonly string[] ProtectedPhrases = new string[2] { "挖掘的巨坑", "黑骨坑" };

	private readonly Dictionary<string, string> _titles;

	private readonly Dictionary<string, string> _markers;

	private readonly Dictionary<string, string> _chapterSubtitles;

	private readonly Dictionary<string, string> _names;

	private readonly Dictionary<string, string> _internationalTitles;

	private readonly Dictionary<string, string> _internationalMarkers;

	private readonly Dictionary<string, string> _internationalChapterSubtitles;

	private readonly Dictionary<string, string> _internationalNames;

	private readonly KeyValuePair<string, string>[] _orderedNationalReplacements;

	private readonly KeyValuePair<string, string>[] _orderedInternationalReplacements;

	private NationalNameCatalog(NationalNameFile data)
	{
		_titles = new Dictionary<string, string>(data.Titles, StringComparer.Ordinal);
		_markers = new Dictionary<string, string>(data.Markers, StringComparer.Ordinal);
		_chapterSubtitles = new Dictionary<string, string>(data.ChapterSubtitles, StringComparer.Ordinal);
		_names = new Dictionary<string, string>(data.Names, StringComparer.Ordinal);
		_internationalTitles = BuildReverseMap(_titles);
		_internationalMarkers = BuildReverseMap(_markers);
		_internationalChapterSubtitles = BuildReverseMap(_chapterSubtitles);
		_internationalNames = BuildReverseMap(_names);
		_orderedNationalReplacements = (from pair in MergeNationalMaps()
			where pair.Key.Length > 0 && !string.Equals(pair.Key, pair.Value, StringComparison.Ordinal)
			orderby pair.Key.Length descending
			select pair).ToArray();
		_orderedInternationalReplacements = (from pair in MergeInternationalMaps()
			where pair.Key.Length > 0 && !string.Equals(pair.Key, pair.Value, StringComparison.Ordinal)
			orderby pair.Key.Length descending
			select pair).ToArray();
	}

	public static NationalNameCatalog Load(string path)
	{
		if (!File.Exists(path))
		{
			throw new FileNotFoundException("缺少国服名称对照表", path);
		}
		return new NationalNameCatalog(JsonSerializer.Deserialize<NationalNameFile>(File.ReadAllText(path, Encoding.UTF8), new JsonSerializerOptions
		{
			PropertyNameCaseInsensitive = true
		}) ?? throw new InvalidDataException("国服名称对照表为空"));
	}

	public void Apply(IEnumerable<ChapterData> chapters, NameDisplayMode mode)
	{
		foreach (ChapterData chapter in chapters)
		{
			chapter.DisplaySubtitle = GetChapterSubtitle(chapter.Subtitle, mode);
			foreach (GuideTask task in chapter.Tasks)
			{
				task.DisplayTitle = GetDisplayText(task.Title, mode);
				task.DisplayObjective = ResolveText(task.Objective, mode);
				task.DisplayNotice = ResolveText(task.Notice, mode);
				task.DisplayTips = task.Tips.Select((string tip) => ResolveText(tip, mode)).ToList();
				foreach (GuideReward reward in task.Rewards)
				{
					reward.DisplayText = ResolveText(reward.Text, mode);
				}
				foreach (GuideBoss boss in task.Bosses)
				{
					boss.DisplayName = ResolveText(boss.Name, mode);
				}
			}
		}
	}

	public string GetDisplayText(string source, NameDisplayMode mode)
	{
		if (string.IsNullOrWhiteSpace(source))
		{
			return source;
		}
		if (mode != 0)
		{
			return GetInternationalDisplayText(source);
		}
		return GetNationalDisplayText(source);
	}

	public string GetMarkerText(string source, NameDisplayMode mode)
	{
		if (string.IsNullOrWhiteSpace(source))
		{
			return source;
		}
		if (mode != 0)
		{
			return GetInternationalDisplayText(source);
		}
		return GetNationalDisplayText(source);
	}

	public string GetChapterSubtitle(string source, NameDisplayMode mode)
	{
		if (string.IsNullOrWhiteSpace(source))
		{
			return source;
		}
		if (mode != 0)
		{
			return GetInternationalDisplayText(source);
		}
		return GetNationalDisplayText(source);
	}

	public string ResolveText(string source, NameDisplayMode mode)
	{
		if (string.IsNullOrWhiteSpace(source))
		{
			return source;
		}
		if (mode == NameDisplayMode.International)
		{
			return GetInternationalDisplayText(source);
		}
		return GetNationalDisplayText(source);
	}

	private string GetNationalDisplayText(string source)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
		string text = source;
		for (int i = 0; i < ProtectedPhrases.Length; i++)
		{
			string text2 = ProtectedPhrases[i];
			if (text.Contains(text2, StringComparison.Ordinal))
			{
				string text3 = $"\ue000{i}\ue001";
				dictionary[text3] = text2;
				text = text.Replace(text2, text3, StringComparison.Ordinal);
			}
		}
		text = ReplaceLongestMatch(text, _orderedNationalReplacements);
		foreach (KeyValuePair<string, string> item in dictionary)
		{
			text = text.Replace(item.Key, item.Value, StringComparison.Ordinal);
		}
		return text;
	}

	private string GetInternationalDisplayText(string source)
	{
		return ReplaceLongestMatch(source, _orderedInternationalReplacements);
	}

	private static string ReplaceLongestMatch(string source, IReadOnlyList<KeyValuePair<string, string>> replacements)
	{
		StringBuilder stringBuilder = new StringBuilder(source.Length);
		int num = 0;
		while (num < source.Length)
		{
			KeyValuePair<string, string>? keyValuePair = null;
			foreach (KeyValuePair<string, string> replacement in replacements)
			{
				if (source.AsSpan(num).StartsWith(replacement.Key, StringComparison.Ordinal))
				{
					keyValuePair = replacement;
					break;
				}
			}
			if (keyValuePair.HasValue)
			{
				KeyValuePair<string, string> valueOrDefault = keyValuePair.GetValueOrDefault();
				stringBuilder.Append(valueOrDefault.Value);
				num += valueOrDefault.Key.Length;
			}
			else
			{
				stringBuilder.Append(source[num]);
				num++;
			}
		}
		return stringBuilder.ToString();
	}

	private Dictionary<string, string> MergeNationalMaps()
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
		AddReplacements(dictionary, _chapterSubtitles);
		AddReplacements(dictionary, _titles);
		AddReplacements(dictionary, _markers);
		AddReplacements(dictionary, _names);
		return dictionary;
	}

	private Dictionary<string, string> MergeInternationalMaps()
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
		AddReplacements(dictionary, _internationalChapterSubtitles);
		AddReplacements(dictionary, _internationalTitles);
		AddReplacements(dictionary, _internationalMarkers);
		AddReplacements(dictionary, _internationalNames);
		return dictionary;
	}

	private static void AddReplacements(IDictionary<string, string> target, IReadOnlyDictionary<string, string> source)
	{
		foreach (KeyValuePair<string, string> item in source)
		{
			if (item.Key.Length > 0 && item.Value.Length > 0)
			{
				target[item.Key] = item.Value;
			}
		}
	}

	private static Dictionary<string, string> BuildReverseMap(IReadOnlyDictionary<string, string> sourceToNational)
	{
		Dictionary<string, string> dictionary = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (KeyValuePair<string, string> item in sourceToNational)
		{
			if (item.Key.Length != 0 && item.Value.Length != 0 && !string.Equals(item.Key, item.Value, StringComparison.Ordinal))
			{
				dictionary.TryAdd(item.Value, item.Key);
			}
		}
		return dictionary;
	}
}
