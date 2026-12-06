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
    /// Suggests only words whose letters all appear in the swipe path in order, with exactly the same first
    /// and last letters as the path. A doubled letter needs to appear in the path only once.
    /// </summary>
    /// <remarks>
    /// Words that meet the layout's estimated minimum length rank first. Within each group, words are ranked by
    /// Damerau-Levenshtein distance to the path, then by frequency, then by ordinal spelling.
    /// </remarks>
    public sealed class StrictSwipeSuggester : SwipeSuggester
    {
        private readonly Dictionary<int, WordEntry[]> candidatesByEndpoint;
        private readonly KeyboardLayout layout;

        /// <summary>
        /// Initializes a strict suggester for the English QWERTY layout.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <exception cref="ArgumentNullException"><paramref name="words"/> is null.</exception>
        public StrictSwipeSuggester(IEnumerable<string> words)
            : this(words, KeyboardLayout.Qwerty, NoFrequencies) { }

        /// <summary>
        /// Initializes a strict suggester for English QWERTY with word frequencies.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="wordFrequencies">
        /// Word frequencies, matched case-insensitively, that order words with equal edit distance.
        /// All values must be finite and non-negative; valid entries outside <paramref name="words"/> do not affect ranking.
        /// </param>
        /// <exception cref="ArgumentNullException">
        /// <paramref name="words"/> or <paramref name="wordFrequencies"/> is null.
        /// </exception>
        /// <exception cref="ArgumentException">A frequency key is null or whitespace.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A frequency is negative, NaN, or infinite.</exception>
        public StrictSwipeSuggester(IEnumerable<string> words, IReadOnlyDictionary<string, double> wordFrequencies)
            : this(words, KeyboardLayout.Qwerty, wordFrequencies) { }

        /// <summary>
        /// Initializes a strict suggester for a custom keyboard layout.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="layout">Layout whose rows (<see cref="KeyboardKey.Y"/>) are used to estimate word length.</param>
        /// <exception cref="ArgumentNullException"><paramref name="words"/> or <paramref name="layout"/> is null.</exception>
        public StrictSwipeSuggester(IEnumerable<string> words, KeyboardLayout layout)
            : this(words, layout, NoFrequencies) { }

        /// <summary>
        /// Initializes a strict suggester for a custom layout with word frequencies.
        /// </summary>
        /// <param name="words">The dictionary of words. Blank entries are ignored.</param>
        /// <param name="layout">Layout whose rows (<see cref="KeyboardKey.Y"/>) are used to estimate word length.</param>
        /// <param name="wordFrequencies">
        /// Word frequencies, matched case-insensitively, that order words with equal edit distance.
        /// All values must be finite and non-negative; valid entries outside <paramref name="words"/> do not affect ranking.
        /// </param>
        /// <exception cref="ArgumentNullException">Any argument is null.</exception>
        /// <exception cref="ArgumentException">A frequency key is null or whitespace.</exception>
        /// <exception cref="ArgumentOutOfRangeException">A frequency is negative, NaN, or infinite.</exception>
        public StrictSwipeSuggester(IEnumerable<string> words, KeyboardLayout layout, IReadOnlyDictionary<string, double> wordFrequencies)
            : base(words, wordFrequencies)
        {
            this.layout = layout ?? throw new ArgumentNullException(nameof(layout));
            candidatesByEndpoint = WordEntries
                .GroupBy(x => GetEndpointKey(x.NormalizedWord[0], x.NormalizedWord[x.NormalizedWord.Length - 1]))
                .ToDictionary(x => x.Key, x => x.ToArray());
        }

        private protected override IReadOnlyList<string> GetSuggestionsCore(string path, int maxCount)
        {
            if (!candidatesByEndpoint.TryGetValue(GetEndpointKey(path[0], path[path.Length - 1]), out var candidates))
            {
                return Array.Empty<string>();
            }

            int minimumWordLength = layout.EstimateMinimumWordLength(path);
            var workspace = new TextDistance.Workspace();
            var top = CreateTopCandidateBuffer(Math.Min(maxCount, candidates.Length), EditDistanceCandidate.Comparer);
            AddMatches(belowEstimate: false);
            if (!top.IsFull && minimumWordLength > 1)
            {
                AddMatches(belowEstimate: true);
            }

            return top.FinalizeSortedCandidates().Select(x => x.Word).ToArray();

            void AddMatches(bool belowEstimate)
            {
                foreach (WordEntry entry in candidates)
                {
                    string word = entry.NormalizedWord;
                    if ((word.Length < minimumWordLength) != belowEstimate || !IsExactOrderedMatch(path, word))
                    {
                        continue;
                    }

                    // When full, the worst candidate is from the current group.
                    int bound = top.IsFull ? top.Worst.Distance : int.MaxValue;
                    int distance = workspace.GetDistance(path, word, bound);
                    top.Add(new EditDistanceCandidate(entry.Word, distance, entry.Frequency, belowEstimate));
                }
            }
        }

        private static int GetEndpointKey(char first, char last)
        {
            return (first << 16) | last;
        }
    }
}
