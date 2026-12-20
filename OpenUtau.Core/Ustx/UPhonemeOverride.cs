using YamlDotNet.Serialization;

namespace OpenUtau.Core.Ustx {
    public class UPhonemeOverride {
        public int index;
        public string? phoneme;
        public int? offset;
        public float? preutterDelta;
        public float? overlapDelta;
        public float? attackTimeDelta;
        public float? releaseTimeDelta;

        [YamlIgnore]
        public bool IsEmpty => string.IsNullOrWhiteSpace(phoneme) && !offset.HasValue
            && !preutterDelta.HasValue && !overlapDelta.HasValue && !attackTimeDelta.HasValue && !releaseTimeDelta.HasValue;

        public UPhonemeOverride Clone() {
            return new UPhonemeOverride() {
                index = index,
                phoneme = phoneme,
                offset = offset,
                preutterDelta = preutterDelta,
                overlapDelta = overlapDelta,
                attackTimeDelta = attackTimeDelta,
                releaseTimeDelta = releaseTimeDelta,
            };
        }
    }
}
