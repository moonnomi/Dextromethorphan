namespace Dextromethorphan.Core.Models;

public enum WordTimingStage { Preparing, Listening, Matching }

/// <param name="Fraction">How much of the whole job is done, from 0 to 1.</param>
public readonly record struct WordTimingProgress(WordTimingStage Stage, double Fraction);

public enum WordTimingFilesState { Ready, Missing, Damaged, Unsupported }

/// <param name="Problems">The files that are missing or are not the expected ones.</param>
/// <param name="Bytes">Space taken by the files that are there.</param>
public sealed record WordTimingFiles(string Folder, WordTimingFilesState State, IReadOnlyList<string> Problems, long Bytes);

/// <summary>Something the listener can act on. Its message is written to be shown.</summary>
/// <summary>One of the files word timing needs, as its makers publish it.</summary>
public sealed record WordTimingDownload(string Name, string Purpose, string Maker, string License, long Bytes, string Page);

public readonly record struct WordTimingDownloadProgress(string Name, long Bytes, long Total, bool Preparing);

public sealed class WordTimingException(string message, Exception? inner = null) : Exception(message, inner);
