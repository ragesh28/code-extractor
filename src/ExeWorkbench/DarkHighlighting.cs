using System.IO;
using System.Xml;
using ICSharpCode.AvalonEdit.Highlighting;
using ICSharpCode.AvalonEdit.Highlighting.Xshd;

namespace ExeWorkbench;

internal static class DarkHighlighting
{
    private static readonly Lazy<IHighlightingDefinition> CSharp = new(() => Load("""
        <SyntaxDefinition name="C#" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="Comment" foreground="#8BA39C" />
          <Color name="String" foreground="#E3BC8D" />
          <Color name="Keyword" foreground="#C7AEF6" />
          <Color name="Literal" foreground="#9CCDFA" />
          <RuleSet>
            <Span color="Comment" begin="//" />
            <Span color="Comment" begin="/\*" end="\*/" multiline="true" />
            <Span color="String" begin='"' end='"'>
              <RuleSet><Span begin="\\" end="." /></RuleSet>
            </Span>
            <Span color="String" begin="'" end="'">
              <RuleSet><Span begin="\\" end="." /></RuleSet>
            </Span>
            <Keywords color="Keyword">
              <Word>using</Word><Word>namespace</Word><Word>class</Word><Word>struct</Word><Word>record</Word><Word>interface</Word>
              <Word>public</Word><Word>private</Word><Word>protected</Word><Word>internal</Word><Word>sealed</Word><Word>abstract</Word>
              <Word>override</Word><Word>virtual</Word><Word>static</Word><Word>readonly</Word><Word>const</Word><Word>partial</Word>
              <Word>void</Word><Word>new</Word><Word>return</Word><Word>this</Word><Word>base</Word><Word>var</Word><Word>get</Word><Word>set</Word><Word>init</Word>
              <Word>if</Word><Word>else</Word><Word>switch</Word><Word>case</Word><Word>when</Word><Word>default</Word><Word>break</Word>
              <Word>try</Word><Word>catch</Word><Word>finally</Word><Word>throw</Word><Word>while</Word><Word>for</Word><Word>foreach</Word>
              <Word>in</Word><Word>out</Word><Word>ref</Word><Word>async</Word><Word>await</Word><Word>yield</Word><Word>is</Word><Word>as</Word>
              <Word>bool</Word><Word>byte</Word><Word>char</Word><Word>decimal</Word><Word>int</Word><Word>long</Word><Word>string</Word><Word>object</Word>
            </Keywords>
            <Keywords color="Literal"><Word>true</Word><Word>false</Word><Word>null</Word></Keywords>
            <Rule color="Literal">\b(?:0x[0-9A-Fa-f]+|[0-9]+(?:\.[0-9]+)?)\b</Rule>
          </RuleSet>
        </SyntaxDefinition>
        """));

    private static readonly Lazy<IHighlightingDefinition> Json = new(() => Load("""
        <SyntaxDefinition name="JSON" xmlns="http://icsharpcode.net/sharpdevelop/syntaxdefinition/2008">
          <Color name="String" foreground="#E3BC8D" />
          <Color name="Literal" foreground="#9CCDFA" />
          <RuleSet>
            <Span color="String" begin='"' end='"'><RuleSet><Span begin="\\" end="." /></RuleSet></Span>
            <Keywords color="Literal"><Word>true</Word><Word>false</Word><Word>null</Word></Keywords>
            <Rule color="Literal">-?[0-9]+(?:\.[0-9]+)?</Rule>
          </RuleSet>
        </SyntaxDefinition>
        """));

    public static IHighlightingDefinition? ForExtension(string extension) => extension.ToLowerInvariant() switch
    {
        ".cs" => CSharp.Value,
        ".json" => Json.Value,
        _ => null
    };

    private static IHighlightingDefinition Load(string definition)
    {
        using var input = XmlReader.Create(new StringReader(definition));
        return HighlightingLoader.Load(input, HighlightingManager.Instance);
    }
}
