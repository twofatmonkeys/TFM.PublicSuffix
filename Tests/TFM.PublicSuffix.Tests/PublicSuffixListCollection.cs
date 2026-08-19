namespace TFM.PublicSuffix.Tests
{
    /// <summary>
    /// Puts every test that touches the current list into one collection, so xunit runs them in sequence.
    /// </summary>
    /// <remarks>
    /// The list in use is process wide by design, so a refresh test swapping one in while a parsing test
    /// reads it would fail intermittently and for no reason either test could show. Test classes run in
    /// parallel by default; sharing a collection is what stops these two from doing so.
    /// </remarks>
    [CollectionDefinition(Name)]
    public class PublicSuffixListCollection
    {
        public const string Name = "The public suffix list";
    }
}
