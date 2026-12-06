// Copyright 2018 - 2026 Daniil Goncharov <neargye@gmail.com>.
//
// Licensed under the Apache License, Version 2.0 (the "License");
// you may not use this file except in compliance with the License.
// You may obtain a copy of the License at
//
//     http://www.apache.org/licenses/LICENSE-2.0
//
// Unless required by applicable law or agreed to in writing, software
// distributed under the License is distributed on an "AS IS" BASIS,
// WITHOUT WARRANTIES OR CONDITIONS OF ANY KIND, either express or implied.
// See the License for the specific language governing permissions and
// limitations under the License.

#nullable enable

using System;
using System.Collections.Generic;
using System.Linq;

namespace SwipeType
{
    /// <summary>
    /// Ranks words by key positions, tolerating imprecise swipes. Recommended for swipe input.
    /// </summary>
    /// <remarks>
    /// Path characters outside the layout are ignored; words containing them may be omitted.
    /// Exact ordered matches with matching endpoints rank first; below the estimated minimum length, only if the path
    /// follows their key transitions. Inexact matches are dropped only below a conservative length bound.
    /// Within each class, words are ranked by geometric score with the optional frequency boost, then edit distance and spelling.
    /// </remarks>
    public sealed class GeometricSwipeSuggester : SwipeSuggester
    {
        private const double MissingLetterCost = 1.35;
        private const double RepeatedLetterCost = 0.3;
        private const double ExtraPathCharacterCost = 0.03;
        private const double EndpointWeight = 1.5;
        private const double LengthDifferenceWeight = 0.08;
        private const double UnsupportedCharacterCost = 2.0;
        private const double NearbyKeyRadius = 1.25;
        private const double HalfKeyWidth = 0.5;
        private const double ExactOrderedMatchBoost = 2.0;
        private const double NearbyOrderedMatchBoost = 1.0;
        private const double OrderedMatchLetterBoost = 0.1;
        private const double FrequencyWeight = 8.0;

        private readonly Dictionary<int, WordEntry[]> candidatesByEndpoint;
        private readonly KeyboardLayout layout;
        private readonly char[][]? nearbyKeys;

        /// <summary>
        /// Initializes a geometric suggester for the English QWERTY layout.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <exception cref="ArgumentNullException"><paramref name="words"/> is null.</exception>
        public GeometricSwipeSuggester(IEnumerable<string> words)
            : this(words, KeyboardLayout.Qwerty, NoFrequencies) { }

        /// <summary>
        /// Initializes a geometric suggester for the English QWERTY layout with word frequencies.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="wordFrequencies">
        /// Word frequencies, matched case-insensitively. All values must be finite and non-negative.
        /// Valid entries outside <paramref name="words"/> have no effect; ranking changes only within each match class.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="words"/> or <paramref name="wordFrequencies"/> is null.
        /// </exception>
        /// <exception cref="ArgumentException">A frequency key is null or whitespace.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A frequency is negative, NaN, or infinite.</exception>
        public GeometricSwipeSuggester(IEnumerable<string> words, IReadOnlyDictionary<string, double> wordFrequencies)
            : this(words, KeyboardLayout.Qwerty, wordFrequencies) { }

        /// <summary>
        /// Initializes a geometric suggester for a custom keyboard layout.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="layout">Keyboard layout used for geometric scoring.</param>
        /// <exception cref="ArgumentNullException"><paramref name="words"/> or <paramref name="layout"/> is null.</exception>
        public GeometricSwipeSuggester(IEnumerable<string> words, KeyboardLayout layout)
            : this(words, layout, NoFrequencies) { }

        /// <summary>
        /// Initializes a geometric suggester for a custom keyboard layout with word frequencies.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="layout">Keyboard layout used for geometric scoring.</param>
        /// <param name="wordFrequencies">
        /// Word frequencies, matched case-insensitively. All values must be finite and non-negative.
        /// Valid entries outside <paramref name="words"/> have no effect; ranking changes only within each match class.
        /// </param>
        /// <exception cref="ArgumentNullException">Any argument is null.</exception>
        /// <exception cref="ArgumentException">A frequency key is null or whitespace.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A frequency is negative, NaN, or infinite.</exception>
        public GeometricSwipeSuggester(IEnumerable<string> words, KeyboardLayout layout, IReadOnlyDictionary<string, double> wordFrequencies)
            : base(words, wordFrequencies)
        {
            this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
            nearbyKeys = layout.Distances == null ? null : CreateNearbyKeys(layout);
            candidatesByEndpoint = WordEntries
                .GroupBy(x => GetEndpointKey(x.NormalizedWord[0], x.NormalizedWord[x.NormalizedWord.Length - 1]))
                .ToDictionary(x => x.Key, x => x.ToArray());
        }

        private protected override IReadOnlyList<string> GetSuggestionsCore(string path, int maxCount)
        {
            string supportedPath = GetSupportedPath(path);
            if (supportedPath.Length == 0)
            {
                return Array.Empty<string>();
            }

            List<ScoredWord> top = GetTopSuggestions(supportedPath, GetPathKeyIndexes(supportedPath), maxCount);
            var suggestions = new string[top.Count];
            for (int i = 0; i < suggestions.Length; ++i)
            {
                suggestions[i] = top[i].Word;
            }

            return suggestions;
        }

        private List<ScoredWord> GetTopSuggestions(string path, int[] pathKeyIndexes, int count)
        {
            List<WordEntry[]> endpointBuckets = GetEndpointBuckets(path);
            if (endpointBuckets.Count == 0)
            {
                return new List<ScoredWord>();
            }

            // Row crossings can overshoot the estimate, so only the lower bound drops inexact matches.
            int minimumLength = layout.EstimateMinimumWordLength(path);
            int lengthLowerBound = layout.EstimateWordLengthLowerBound(path);
            int maximumLength = path.Length + 2;
            // Endpoint-only fallback when no neighbor meets the length estimate.
            if (!endpointBuckets.Any(bucket => bucket.Any(entry =>
                entry.NormalizedWord.Length >= minimumLength && entry.CollapsedLength <= maximumLength)))
            {
                minimumLength = 0;
                lengthLowerBound = 0;
                maximumLength = int.MaxValue;
            }

            var matchedLetterEnds = new bool[path.Length];
            var ranks = new MatchRank[endpointBuckets.Sum(bucket => bucket.Length)];
            var counts = new int[(int)MatchRank.Rejected];
            int candidateCount = 0;
            int index = 0;
            foreach (WordEntry[] bucket in endpointBuckets)
            {
                foreach (WordEntry entry in bucket)
                {
                    MatchRank rank = GetMatchRank(path, pathKeyIndexes, entry, minimumLength, lengthLowerBound, maximumLength, matchedLetterEnds);
                    ranks[index++] = rank;
                    if (rank != MatchRank.Rejected)
                    {
                        ++counts[(int)rank];
                        ++candidateCount;
                    }
                }
            }

            var previousAlignmentRow = new double[path.Length + 1];
            var currentAlignmentRow = new double[path.Length + 1];
            var comparer = new ScoredWordComparer(path);
            var top = new List<ScoredWord>(Math.Min(count, candidateCount));

            // Class outranks score; skip classes that cannot enter the result.
            for (int rank = 0; rank < counts.Length && top.Count < count; ++rank)
            {
                int rankCount = Math.Min(count - top.Count, counts[rank]);
                if (rankCount == 0)
                {
                    continue;
                }

                var rankTop = CreateTopCandidateBuffer(rankCount, comparer);
                index = 0;
                foreach (WordEntry[] bucket in endpointBuckets)
                {
                    foreach (WordEntry entry in bucket)
                    {
                        if (ranks[index++] == (MatchRank)rank)
                        {
                            rankTop.Add(ScoreWord(path, pathKeyIndexes, entry, (MatchRank)rank, previousAlignmentRow, currentAlignmentRow));
                        }
                    }
                }

                top.AddRange(rankTop.FinalizeSortedCandidates());
            }

            return top;
        }

        private MatchRank GetMatchRank(string path, int[] pathKeyIndexes, WordEntry entry, int minimumLength, int lengthLowerBound, int maximumLength, bool[] matchedLetterEnds)
        {
            if (entry.CollapsedLength > maximumLength)
            {
                return MatchRank.Rejected;
            }

            string word = entry.NormalizedWord;
            if (IsExactOrderedMatch(path, word))
            {
                if (word.Length >= minimumLength)
                {
                    return MatchRank.Exact;
                }

                return FollowsKeyTransitions(pathKeyIndexes, word, matchedLetterEnds) ? MatchRank.ShortExact : MatchRank.ShortExactWithDetour;
            }

            if (word.Length < lengthLowerBound)
            {
                return MatchRank.Rejected;
            }

            return HasNearbyOrderedMatch(pathKeyIndexes, word) ? MatchRank.Nearby : MatchRank.Unordered;
        }

        // Rejects chance subsequences of long swipes: between matched letters the path may cross only the keys
        // in between, plus half a key. Any occurrence of a letter may match.
        private bool FollowsKeyTransitions(int[] pathKeyIndexes, string word, bool[] matchedLetterEnds)
        {
            // matchedLetterEnds[i]: the letters so far match in order, the current one at i.
            int from = layout.GetKeyIndex(word[0]);
            int to = from;
            bool withinTransition = true;
            for (int i = 0; i < pathKeyIndexes.Length; ++i)
            {
                withinTransition &= IsWithinTransition(pathKeyIndexes[i], from, to);
                matchedLetterEnds[i] = withinTransition && pathKeyIndexes[i] == to;
            }

            for (int letter = 1; letter < word.Length; ++letter)
            {
                if (word[letter] == word[letter - 1])
                {
                    continue;
                }

                from = to;
                to = layout.GetKeyIndex(word[letter]);
                bool matched = false;
                withinTransition = false;
                for (int i = 0; i < pathKeyIndexes.Length; ++i)
                {
                    // Both letters' keys lie within the transition.
                    bool previousLetterEnds = matchedLetterEnds[i];
                    matchedLetterEnds[i] = withinTransition && pathKeyIndexes[i] == to;
                    matched |= matchedLetterEnds[i];
                    withinTransition = previousLetterEnds || (withinTransition && IsWithinTransition(pathKeyIndexes[i], from, to));
                }

                if (!matched)
                {
                    return false;
                }
            }

            // The path tail must stay within the last transition.
            withinTransition = false;
            for (int i = 0; i < pathKeyIndexes.Length; ++i)
            {
                withinTransition = matchedLetterEnds[i] || (withinTransition && IsWithinTransition(pathKeyIndexes[i], from, to));
            }

            return withinTransition;
        }

        private bool IsWithinTransition(int keyIndex, int fromIndex, int toIndex)
        {
            KeyboardKey key = layout.Keys[keyIndex];
            KeyboardKey from = layout.Keys[fromIndex];
            KeyboardKey to = layout.Keys[toIndex];
            return key.X >= Math.Min(from.X, to.X) - HalfKeyWidth && key.X <= Math.Max(from.X, to.X) + HalfKeyWidth &&
                key.Y >= Math.Min(from.Y, to.Y) - HalfKeyWidth && key.Y <= Math.Max(from.Y, to.Y) + HalfKeyWidth;
        }

        private List<WordEntry[]> GetEndpointBuckets(string path)
        {
            char pathFirst = path[0];
            char pathLast = path[path.Length - 1];
            var buckets = new List<WordEntry[]>();
            if (nearbyKeys == null)
            {
                foreach (var bucket in candidatesByEndpoint)
                {
                    char candidateFirst = (char)(bucket.Key >> 16);
                    char candidateLast = (char)bucket.Key;
                    if (GetKeyDistance(pathFirst, candidateFirst) <= NearbyKeyRadius &&
                        GetKeyDistance(pathLast, candidateLast) <= NearbyKeyRadius)
                    {
                        buckets.Add(bucket.Value);
                    }
                }

                return buckets;
            }

            foreach (char first in nearbyKeys[layout.GetKeyIndex(pathFirst)])
            {
                foreach (char last in nearbyKeys[layout.GetKeyIndex(pathLast)])
                {
                    if (candidatesByEndpoint.TryGetValue(GetEndpointKey(first, last), out var bucket))
                    {
                        buckets.Add(bucket);
                    }
                }
            }

            return buckets;
        }

        private ScoredWord ScoreWord(string path, int[] pathKeyIndexes, WordEntry wordEntry, MatchRank orderedMatchRank, double[] previousAlignmentRow, double[] currentAlignmentRow)
        {
            string word = wordEntry.NormalizedWord;
            double alignmentScore = GetAlignmentScore(pathKeyIndexes, word, previousAlignmentRow, currentAlignmentRow);
            double endpointScore = EndpointWeight * (GetKeyDistance(path[0], word[0]) + GetKeyDistance(path[path.Length - 1], word[word.Length - 1]));
            double lengthScore = LengthDifferenceWeight * Math.Abs(path.Length - word.Length);
            double orderedMatchScore = -GetOrderedMatchBoost(orderedMatchRank, word.Length);
            double frequencyScore = -FrequencyWeight * wordEntry.FrequencyBoost;

            double score = alignmentScore + endpointScore + lengthScore + orderedMatchScore + frequencyScore;
            return new ScoredWord(wordEntry.Word, word, score);
        }

        private double GetAlignmentScore(int[] pathKeyIndexes, string word, double[] previousAlignmentRow, double[] currentAlignmentRow)
        {
            double[] previous = previousAlignmentRow;
            double[] current = currentAlignmentRow;
            double[]? keyDistances = layout.Distances;

            previous[0] = 0.0;
            for (int j = 1; j <= pathKeyIndexes.Length; ++j)
            {
                previous[j] = previous[j - 1] + ExtraPathCharacterCost;
            }

            for (int i = 1; i <= word.Length; ++i)
            {
                int wordKeyIndex = GetKeyIndex(word[i - 1]);

                // Repeated letters have a lower omission cost because a swipe may pass their key only once.
                double missingLetterCost = i > 1 && word[i - 1] == word[i - 2] ? RepeatedLetterCost : MissingLetterCost;
                current[0] = previous[0] + missingLetterCost;
                int distanceRow = keyDistances != null && wordKeyIndex >= 0 ? wordKeyIndex * layout.Count : -1;

                for (int j = 1; j <= pathKeyIndexes.Length; ++j)
                {
                    double keyDistance = distanceRow >= 0
                        ? keyDistances![distanceRow + pathKeyIndexes[j - 1]]
                        : GetKeyDistance(wordKeyIndex, pathKeyIndexes[j - 1]);
                    double match = previous[j - 1] + keyDistance;
                    double skipPath = current[j - 1] + ExtraPathCharacterCost;
                    double missWord = previous[j] + missingLetterCost;

                    current[j] = Math.Min(Math.Min(match, skipPath), missWord);
                }

                var temp = previous;
                previous = current;
                current = temp;
            }

            return previous[pathKeyIndexes.Length];
        }

        private static double GetOrderedMatchBoost(MatchRank orderedMatchRank, int wordLength)
        {
            if (orderedMatchRank == MatchRank.Exact || orderedMatchRank == MatchRank.ShortExact)
            {
                return ExactOrderedMatchBoost + (OrderedMatchLetterBoost * wordLength);
            }

            if (orderedMatchRank == MatchRank.Nearby)
            {
                return NearbyOrderedMatchBoost + (OrderedMatchLetterBoost * wordLength);
            }

            return 0.0;
        }

        private bool HasNearbyOrderedMatch(int[] pathKeyIndexes, string word)
        {
            int pathIndex = 0;
            for (int i = 0; i < word.Length; ++i)
            {
                // A repeated letter reuses the path key matched for the previous letter.
                if (i > 0 && word[i] == word[i - 1])
                {
                    continue;
                }

                int wordKeyIndex = GetKeyIndex(word[i]);
                bool found = false;
                while (pathIndex < pathKeyIndexes.Length)
                {
                    if (GetKeyDistance(pathKeyIndexes[pathIndex], wordKeyIndex) <= NearbyKeyRadius)
                    {
                        found = true;
                        ++pathIndex;
                        break;
                    }

                    ++pathIndex;
                }

                if (!found)
                {
                    return false;
                }
            }

            return true;
        }

        private double GetKeyDistance(char first, char second)
        {
            int firstIndex = layout.GetKeyIndex(first);
            int secondIndex = layout.GetKeyIndex(second);
            if (firstIndex < 0 || secondIndex < 0)
            {
                return first == second ? 0.0 : UnsupportedCharacterCost;
            }

            return layout.GetDistance(firstIndex, secondIndex);
        }

        private double GetKeyDistance(int firstIndex, int secondIndex)
        {
            if (firstIndex < 0 || secondIndex < 0)
            {
                return UnsupportedCharacterCost;
            }

            return layout.GetDistance(firstIndex, secondIndex);
        }

        private int GetKeyIndex(char value)
        {
            return layout.GetKeyIndex(value);
        }

        private int[] GetPathKeyIndexes(string path)
        {
            var indexes = new int[path.Length];
            for (int i = 0; i < path.Length; ++i)
            {
                indexes[i] = layout.GetKeyIndex(path[i]);
            }

            return indexes;
        }

        private static int GetEndpointKey(char first, char last)
        {
            return (first << 16) | last;
        }

        private string GetSupportedPath(string path)
        {
            bool containsUnsupportedCharacter = false;
            foreach (char c in path)
            {
                if (layout.GetKeyIndex(c) < 0)
                {
                    containsUnsupportedCharacter = true;
                    break;
                }
            }

            if (!containsUnsupportedCharacter)
            {
                return path;
            }

            var supportedCharacters = new char[path.Length];
            int supportedCharacterCount = 0;
            foreach (char c in path)
            {
                if (layout.GetKeyIndex(c) >= 0)
                {
                    supportedCharacters[supportedCharacterCount++] = c;
                }
            }

            return new string(supportedCharacters, 0, supportedCharacterCount);
        }

        private static char[][] CreateNearbyKeys(KeyboardLayout layout)
        {
            var nearbyKeys = new char[layout.Count][];
            for (int first = 0; first < layout.Count; ++first)
            {
                nearbyKeys[first] = Enumerable.Range(0, layout.Count)
                    .Where(second => layout.GetDistance(first, second) <= NearbyKeyRadius)
                    .Select(layout.GetCharacter)
                    .ToArray();
            }

            return nearbyKeys;
        }

        private enum MatchRank : byte
        {
            Exact,
            ShortExact,
            Nearby,
            ShortExactWithDetour,
            Unordered,
            Rejected
        }

        private readonly struct ScoredWord
        {
            internal ScoredWord(string word, string normalizedWord, double score)
            {
                Word = word;
                NormalizedWord = normalizedWord;
                Score = score;
            }

            internal string Word { get; }

            internal string NormalizedWord { get; }

            internal double Score { get; }
        }

        /// <summary>
        /// Computes edit distance only to break score ties. Keep one comparer per query: its workspace is mutable.
        /// </summary>
        private sealed class ScoredWordComparer : IComparer<ScoredWord>
        {
            private readonly string path;
            private readonly TextDistance.Workspace distanceWorkspace = new TextDistance.Workspace();

            internal ScoredWordComparer(string path)
            {
                this.path = path;
            }

            public int Compare(ScoredWord left, ScoredWord right)
            {
                int scoreComparison = left.Score.CompareTo(right.Score);
                if (scoreComparison != 0)
                {
                    return scoreComparison;
                }

                if (ReferenceEquals(left.NormalizedWord, right.NormalizedWord))
                {
                    return 0;
                }

                int distanceComparison = distanceWorkspace.GetDistance(path, left.NormalizedWord)
                    .CompareTo(distanceWorkspace.GetDistance(path, right.NormalizedWord));
                return distanceComparison != 0
                    ? distanceComparison
                    : string.Compare(left.Word, right.Word, StringComparison.Ordinal);
            }
        }
    }
}
