using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace OpenUtau.Api {
    public class G2pDictionary : IG2p {
        /// <summary>
        /// Dictionaries are stored as a trie for compact footprint and quick access.
        /// See https://en.wikipedia.org/wiki/Trie.
        /// </summary>
        class TrieNode {
            public Dictionary<char, TrieNode> children = new Dictionary<char, TrieNode>();
            public string[] symbols;
        }

        TrieNode root;
        Dictionary<string, bool> phonemeSymbols; // (phoneme, isVowel)
        HashSet<string> glideSymbols;
        readonly bool ignoreCase;

        G2pDictionary(TrieNode root, Dictionary<string, bool> phonemeSymbols, HashSet<string> glideSymbols, bool ignoreCase) {
            this.root = root;
            this.phonemeSymbols = phonemeSymbols;
            this.glideSymbols = glideSymbols;
            this.ignoreCase = ignoreCase;
        }

        /// <summary>
        /// False when the dictionary was built with <see cref="Builder.IgnoreCase"/>:
        /// entries are stored lowercased and queries are lowercased before lookup.
        /// </summary>
        public bool CaseSensitive => !ignoreCase;

        public bool IsValidSymbol(string symbol) {
            return phonemeSymbols.ContainsKey(symbol);
        }

        public bool IsVowel(string symbol) {
            return phonemeSymbols.TryGetValue(symbol, out var isVowel) && isVowel;
        }

        public bool IsGlide(string symbol) {
            return glideSymbols.Contains(symbol);
        }

        public string[] Query(string grapheme) {
            if (ignoreCase) {
                grapheme = grapheme.ToLowerInvariant();
            }
            return QueryTrie(root, grapheme, 0);
        }

        public string[] UnpackHint(string hint, char separator = ' ') {
            return hint.Split(separator)
                .Where(s => phonemeSymbols.ContainsKey(s))
                .ToArray();
        }

        string[] QueryTrie(TrieNode node, string word, int index) {
            if (index == word.Length) {
                if (node.symbols == null) {
                    return null;
                }
                return node.symbols.Clone() as string[];
            }
            if (node.children.TryGetValue(word[index], out var child)) {
                return QueryTrie(child, word, index + 1);
            }
            return null;
        }

        public class Builder {
            TrieNode root;
            Dictionary<string, bool> phonemeSymbols; // (phoneme, isVowel)
            HashSet<string> glideSymbols;
            bool ignoreCase;
            bool hasEntries;

            internal Builder() {
                root = new TrieNode();
                phonemeSymbols = new Dictionary<string, bool>();
                glideSymbols = new HashSet<string>();
            }

            /// <summary>
            /// Add valid symbols of dictionary.
            /// </summary>
            public Builder AddSymbol(string symbol, string type) {
                phonemeSymbols[symbol] = type == "vowel";
                if(type == "semivowel" || type == "liquid") {
                    glideSymbols.Add(symbol);
                } else {
                    glideSymbols.Remove(symbol);
                }
                return this;
            }
            public Builder AddSymbol(string symbol, bool isVowel) {
                phonemeSymbols[symbol] = isVowel;
                return this;
            }
            public Builder AddSymbol(string symbol, bool isVowel, bool isGlide) {
                phonemeSymbols[symbol] = isVowel;
                if (isGlide && !isVowel) {
                    glideSymbols.Add(symbol);
                } else {
                    glideSymbols.Remove(symbol);
                }
                return this;
            }

            /// <summary>
            /// Makes the dictionary case-insensitive: entries are stored lowercased and queries
            /// are lowercased before lookup. Must be called before adding entries.
            /// </summary>
            public Builder IgnoreCase() {
                if (hasEntries) {
                    throw new InvalidOperationException("IgnoreCase() must be called before adding entries.");
                }
                ignoreCase = true;
                return this;
            }

            /// <summary>
            /// Must finish adding symbols before adding entries, otherwise symbols get ignored.
            /// </summary>
            public Builder AddEntry(string grapheme, IEnumerable<string> symbols) {
                if (ignoreCase) {
                    grapheme = grapheme.ToLowerInvariant();
                }
                hasEntries = true;
                BuildTrie(root, grapheme, 0, symbols);
                return this;
            }

            void BuildTrie(TrieNode node, string grapheme, int index, IEnumerable<string> symbols) {
                if (index == grapheme.Length) {
                    node.symbols = symbols
                        .Where(symbol => phonemeSymbols.ContainsKey(symbol))
                        .ToArray();
                    return;
                }
                if (!node.children.TryGetValue(grapheme[index], out var child)) {
                    child = new TrieNode();
                    node.children[grapheme[index]] = child;
                }
                BuildTrie(child, grapheme, index + 1, symbols);
            }

            public Builder Load(string input) {
                var data = Core.Yaml.DefaultDeserializer.Deserialize<G2pDictionaryData>(input);
                return Load(data);
            }

            public Builder Load(TextReader textReader) {
                var data = Core.Yaml.DefaultDeserializer.Deserialize<G2pDictionaryData>(textReader);
                return Load(data);
            }

            public Builder Load(G2pDictionaryData data){
                if (data.symbols != null) {
                    foreach (var symbolData in data.symbols) {
                        AddSymbol(symbolData.symbol, symbolData.type);
                    }
                }
                if (data.entries != null) {
                    foreach (var entry in data.entries) {
                        AddEntry(entry.grapheme, entry.phonemes);
                    }
                }
                return this;
            }

            public G2pDictionary Build() {
                return new G2pDictionary(root, phonemeSymbols, glideSymbols, ignoreCase);
            }
        }

        public static Builder NewBuilder() {
            return new Builder();
        }
    }
}
