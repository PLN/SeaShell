using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Text;

namespace SeaShell.Engine;

/// <summary>
/// Splits C# source files that mix top-level statements and type declarations
/// into separate syntax trees so Roslyn can compile them cleanly.
/// </summary>
static class SourceSplitter
{
	/// <summary>
	/// If a source file mixes top-level statements and type declarations, split it
	/// into two syntax trees: one with types (+ usings), one with top-level statements
	/// (+ usings). This frees the user from the "no top-level statements after class
	/// definitions" restriction.
	///
	/// If the source only has one kind, returns the original tree unchanged.
	/// </summary>
	public static List<SyntaxTree> SplitTopLevelAndTypes(
		SyntaxTree tree, CSharpParseOptions opts, string path)
	{
		var root = tree.GetCompilationUnitRoot();
		var members = root.Members;

		var hasTopLevel = members.OfType<GlobalStatementSyntax>().Any();
		var hasTypes = members.Any(m => m is TypeDeclarationSyntax or NamespaceDeclarationSyntax
			or FileScopedNamespaceDeclarationSyntax or EnumDeclarationSyntax
			or DelegateDeclarationSyntax or RecordDeclarationSyntax);

		// No mixing — return as-is
		if (!hasTopLevel || !hasTypes)
			return new List<SyntaxTree> { tree };

		// Each tree gets the whole source with the other kind of member blanked out, so
		// everything keeps its line and column: compile errors and the line numbers in
		// stack traces refer to the file as written. Usings stay in both trees, attributes
		// ([assembly: ...]) go with the types.
		var source = tree.GetText();
		var statements = members.Where(m => m is GlobalStatementSyntax);
		var others = members.Where(m => m is not GlobalStatementSyntax);
		var attributes = root.AttributeLists.Cast<SyntaxNode>().ToList();

		// The types get a path of their own (a `file` type needs a file with a unique
		// path), mapped back to the script's
		var typesSource = $"#line 1 \"{path}\"\n" + Blank(source, statements);
		if (path.Contains('"')) typesSource = typesSource[(typesSource.IndexOf('\n') + 1)..];

		return new List<SyntaxTree>
		{
			// Types first, so they are available to the top-level code
			CSharpSyntaxTree.ParseText(typesSource, opts, path + ".types", Encoding.UTF8),
			// Top-level statements last (this becomes the entry point)
			CSharpSyntaxTree.ParseText(Blank(source, others.Concat(attributes)), opts, path, Encoding.UTF8),
		};
	}

	/// <summary>
	/// The source with the given nodes overwritten by spaces. Line breaks stay, and so do
	/// preprocessor directives: an <c>#if</c> before a member may end inside it.
	/// </summary>
	private static string Blank(SourceText source, IEnumerable<SyntaxNode> nodes)
	{
		var text = source.ToString().ToCharArray();
		foreach (var node in nodes)
		{
			var keep = node.DescendantTrivia().Where(t => t.IsDirective).Select(t => t.FullSpan).ToList();
			for (var i = node.SpanStart; i < node.Span.End; i++)
			{
				if (keep.Count > 0 && keep.Find(k => k.Contains(i)) is { IsEmpty: false } directive)
					i = directive.End - 1;
				else if (text[i] is not ('\r' or '\n' or '\u0085' or '\u2028' or '\u2029'))
					text[i] = ' ';
			}
		}
		return new string(text);
	}
}
