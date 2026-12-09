#nullable enable
namespace Barotrauma
{
    public class RawLString : LocalizedString
    {
        public override bool UsingDefaultLanguageAsFallback => false;

        /// <summary>
        /// Note: the value is used as-is. Use <see cref="LocalizedString.FromXmlText"/> for text written directly in content XML
        /// that should get the same symbol replacements (e.g. \n -> new line) as texts in text packs.
        /// </summary>
        public RawLString(string value)
        {
            cachedValue = value;
        }

        protected override bool MustRetrieveValue() => false;

        public override bool Loaded => true;
        public override void RetrieveValue() { }
    }
}