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
    /// Base class for swipe suggesters: turns a swipe path into ranked dictionary words.
    /// </summary>
    /// <remarks>
    /// Instances copy the dictionary and support concurrent queries. This base class cannot be extended
    /// outside the library.
    /// </remarks>
    public abstract class SwipeSuggester
    {
        internal static readonly IReadOnlyDictionary<string, double> NoFrequencies = new Dictionary<string, double>();

        private protected SwipeSuggester(IEnumerable<string> words, IReadOnlyDictionary<string, double> wordFrequencies)
        {
            if (words == null)
            {
                throw new ArgumentNullException(nameof(words));
            }

            if (wordFrequencies == null)
            {
                throw new ArgumentNullException(nameof(wordFrequencies));
            }

            var entries = new List<WordEntry>();
            var normalizedWords = new HashSet<string>(StringComparer.Ordinal);
            foreach (string word in words)
            {
                if (string.IsNullOrWhiteSpace(word))
                {
                    continue;
                }

                string trimmedWord = word.Trim();
                string normalizedWord = NormalizeWord(trimmedWord);
                if (normalizedWords.Add(normalizedWord))
                {
                    entries.Add(new WordEntry(trimmedWord, normalizedWord));
                }
            }

            ApplyFrequencyBoosts(entries, normalizedWords, wordFrequencies);
            Words = Array.AsReadOnly(entries.Select(x => x.Word).ToArray());
            WordEntries = entries.ToArray();
        }

        /// <summary>
        /// Gets the trimmed, non-blank dictionary words, keeping the first spelling of case-insensitive duplicates.
        /// </summary>
        /// <remarks>
        /// A listed word can still be unreachable, for example when its letters are not on the keyboard layout.
        /// </remarks>
        public IReadOnlyList<string> Words { get; }

        internal WordEntry[] WordEntries { get; }

        /// <summary>
        /// Returns up to <paramref name="maxCount"/> dictionary words, best match first.
        /// </summary>
        /// <param name="swipePath">
        /// The characters of the keys the swipe passed over, in order. Matching is case-insensitive and
        /// surrounding whitespace is ignored.
        /// </param>
        /// <param name="maxCount">
        /// The maximum number of suggestions to return. Use <see cref="int.MaxValue"/> for the full ranking.
        /// </param>
        /// <returns>
        /// Empty when the path is blank, the count is zero, or no candidates remain.
        /// Reducing the count preserves the order of the remaining results.
        /// </returns>
        /// <exception cref="ArgumentNullException"><paramref name="swipePath"/> is null.</exception>
        /// <exception cref="ArgumentOutOfRangeException"><paramref name="maxCount"/> is negative.</exception>
        /// <exception cref="InsufficientMemoryException">
        /// The path and a candidate word are too long to compare. <see cref="GeometricSwipeSuggester"/> may wrap it in an
        /// <see cref="InvalidOperationException"/>.
        /// </exception>
        public IReadOnlyList<string> GetSuggestions(string swipePath, int maxCount)
        {
            if (swipePath == null)
            {
                throw new ArgumentNullException(nameof(swipePath));
            }

            if (maxCount < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(maxCount), maxCount, "The count must be zero or greater.");
            }

            if (maxCount == 0 || string.IsNullOrWhiteSpace(swipePath))
            {
                return Array.Empty<string>();
            }

            return GetSuggestionsCore(NormalizeWord(swipePath), maxCount);
        }

        /// <summary>
        /// Returns up to <paramref name="maxCount"/> ranked words for a non-blank normalized path.
        /// </summary>
        private protected abstract IReadOnlyList<string> GetSuggestionsCore(string path, int maxCount);

        private protected TopCandidateBuffer<T> CreateTopCandidateBuffer<T>(int count, IComparer<T> comparer)
        {
            return new TopCandidateBuffer<T>(count, comparer, Math.Min(count, WordEntries.Length));
        }

        internal static string NormalizeWord(string value)
        {
            string lower = value.Trim().ToLowerInvariant();
            foreach (char c in lower)
            {
                if (c > 127)
                {
                    // Also fold lowercase variants with the same uppercase form, such as σ and ς.
                    return lower.ToUpperInvariant().ToLowerInvariant();
                }
            }

            return lower;
        }

        private protected static bool IsExactOrderedMatch(string path, string word)
        {
            if (path[0] != word[0] || path[path.Length - 1] != word[word.Length - 1])
            {
                return false;
            }

            int i = 0;
            foreach (char c in path)
            {
                // One visit to a key can match a run of repeated letters.
                while (i < word.Length && c == word[i])
                {
                    ++i;
                }

                if (i == word.Length)
                {
                    return true;
                }
            }

            return false;
        }

        private static void ApplyFrequencyBoosts(IReadOnlyList<WordEntry> entries, HashSet<string> dictionaryWords, IReadOnlyDictionary<string, double> wordFrequencies)
        {
            var frequencies = new Dictionary<string, double>(StringComparer.Ordinal);
            double maxFrequency = 0.0;
            foreach (var pair in wordFrequencies)
            {
                if (string.IsNullOrWhiteSpace(pair.Key))
                {
                    throw new ArgumentException("Frequency keys must not be null or whitespace.", nameof(wordFrequencies));
                }

                double frequency = pair.Value;
                if (double.IsNaN(frequency) || double.IsInfinity(frequency) || frequency < 0.0)
                {
                    throw new ArgumentOutOfRangeException(nameof(wordFrequencies), frequency, $"Frequency for '{pair.Key}' must be finite and zero or greater.");
                }

                if (frequency == 0.0)
                {
                    continue;
                }

                string word = NormalizeWord(pair.Key);
                if (!dictionaryWords.Contains(word))
                {
                    continue;
                }

                if (!frequencies.TryGetValue(word, out double existingFrequency) || frequency > existingFrequency)
                {
                    frequencies[word] = frequency;
                    maxFrequency = Math.Max(maxFrequency, frequency);
                }
            }

            if (maxFrequency <= 0.0)
            {
                return;
            }

            double maxLogFrequency = LogOnePlus(maxFrequency);
            foreach (WordEntry entry in entries)
            {
                if (frequencies.TryGetValue(entry.NormalizedWord, out double frequency))
                {
                    entry.Frequency = frequency;
                    entry.FrequencyBoost = LogOnePlus(frequency) / maxLogFrequency;
                }
            }
        }

        private static double LogOnePlus(double value)
        {
            // Avoid rounding 1 + a tiny positive frequency to 1 (and then dividing 0 by 0).
            return value < 1e-8 ? value * (1.0 - (0.5 * value)) : Math.Log(1.0 + value);
        }

        private static void SiftWorstCandidateUp<T>(List<T> candidates, int index, IComparer<T> comparer)
        {
            while (index > 0)
            {
                int parentIndex = (index - 1) / 2;
                if (comparer.Compare(candidates[parentIndex], candidates[index]) >= 0)
                {
                    break;
                }

                T parent = candidates[parentIndex];
                candidates[parentIndex] = candidates[index];
                candidates[index] = parent;
                index = parentIndex;
            }
        }

        private static void SiftWorstCandidateDown<T>(List<T> candidates, IComparer<T> comparer)
        {
            int index = 0;
            while (true)
            {
                int leftIndex = (2 * index) + 1;
                if (leftIndex >= candidates.Count)
                {
                    return;
                }

                int rightIndex = leftIndex + 1;
                int worstChildIndex = rightIndex < candidates.Count && comparer.Compare(candidates[leftIndex], candidates[rightIndex]) < 0
                    ? rightIndex
                    : leftIndex;
                if (comparer.Compare(candidates[index], candidates[worstChildIndex]) >= 0)
                {
                    return;
                }

                T current = candidates[index];
                candidates[index] = candidates[worstChildIndex];
                candidates[worstChildIndex] = current;
                index = worstChildIndex;
            }
        }

        /// <summary>
        /// Maintains a max-heap containing the best bounded candidate set.
        /// </summary>
        private protected sealed class TopCandidateBuffer<T>
        {
            private readonly List<T> candidates;
            private readonly IComparer<T> comparer;
            private readonly int count;

            internal TopCandidateBuffer(int count, IComparer<T> comparer, int capacity)
            {
                if (count <= 0)
                {
                    throw new ArgumentOutOfRangeException(nameof(count), "Count must be greater than zero.");
                }

                this.count = count;
                this.comparer = comparer ?? throw new ArgumentNullException(nameof(comparer));
                candidates = new List<T>(capacity);
            }

            internal bool IsFull => candidates.Count == count;

            internal T Worst
            {
                get
                {
                    return candidates.Count == count
                        ? candidates[0]
                        : throw new InvalidOperationException("The top-candidate buffer is not full.");
                }
            }

            internal void Add(T candidate)
            {
                if (candidates.Count < count)
                {
                    candidates.Add(candidate);
                    SiftWorstCandidateUp(candidates, candidates.Count - 1, comparer);
                }
                else if (comparer.Compare(candidate, candidates[0]) < 0)
                {
                    candidates[0] = candidate;
                    SiftWorstCandidateDown(candidates, comparer);
                }
            }

            internal List<T> FinalizeSortedCandidates()
            {
                candidates.Sort(comparer);
                return candidates;
            }
        }

        internal sealed class WordEntry
        {
            internal WordEntry(string word, string normalizedWord)
            {
                Word = word;
                NormalizedWord = normalizedWord;
                int collapsedLength = 1;
                for (int i = 1; i < normalizedWord.Length; ++i)
                {
                    if (normalizedWord[i] != normalizedWord[i - 1])
                    {
                        ++collapsedLength;
                    }
                }

                CollapsedLength = collapsedLength;
            }

            internal string Word { get; }

            internal string NormalizedWord { get; }

            /// <summary>
            /// Length of the normalized word with runs of equal letters counted once, as a swipe passes them.
            /// </summary>
            internal int CollapsedLength { get; }

            /// <summary>
            /// Supplied frequency; zero when none was supplied.
            /// </summary>
            internal double Frequency { get; set; }

            /// <summary>
            /// Logarithmic frequency weight in [0, 1]; zero when no frequency was supplied.
            /// </summary>
            internal double FrequencyBoost { get; set; }
        }
    }
}
