using AvaloniaEdit.Document;
using CodeView.Documents;
using CodeView.Navigation;

namespace CodeView.Tests.Navigation;

internal sealed class DocumentSymbolScannerTests
{
    [Test]
    public void ReadsCSharpTypesMembersNestingAndExcludesFieldsAndProperties()
    {
        const string source = """
            namespace Sample.Nested;

            public delegate void Callback(int value);

            public class Outer
            {
                private int _field;
                public string Name { get; set; }
                public Outer() { }
                public void Run() { var local = 1; }
                public string Express() => "ok";

                public record struct Inner(int Id)
                {
                    public Inner() : this(0) => Id = 0;
                    public void Step() { }
                }

                public enum Mode { A, B }
            }

            public interface IService
            {
                void Execute();
            }
            """;

        var result = Read("Sample.cs", source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(result.Symbols.Select(s => (s.Kind, s.Name, s.Depth, s.Qualifier)), Is.EqualTo(new[]
            {
                (DocumentSymbolKind.Delegate, "Callback", 0, (string?)null),
                (DocumentSymbolKind.Class, "Outer", 0, (string?)null),
                (DocumentSymbolKind.Constructor, "Outer", 1, "Outer"),
                (DocumentSymbolKind.Method, "Run", 1, "Outer"),
                (DocumentSymbolKind.Method, "Express", 1, "Outer"),
                (DocumentSymbolKind.Record, "Inner", 1, "Outer"),
                (DocumentSymbolKind.Constructor, "Inner", 2, "Outer.Inner"),
                (DocumentSymbolKind.Method, "Step", 2, "Outer.Inner"),
                (DocumentSymbolKind.Enum, "Mode", 1, "Outer"),
                (DocumentSymbolKind.Interface, "IService", 0, (string?)null),
                (DocumentSymbolKind.Method, "Execute", 1, "IService")
            }));
        });

        var run = result.Symbols.Single(s => s.Name == "Run");
        Assert.That(source.Substring((int)run.Range.Offset, (int)run.Range.Length), Is.EqualTo("Run"));
    }

    [Test]
    public void ReadsCSharpConditionalDirectivesVerbatimIdentifiersAndUnicodeOffsets()
    {
        const string source = """
            // 😀 surrogate prefix
            namespace Demo {
            #if DEBUG
                struct @class
                {
                    void @method() { }
                }
            #endif
            }
            """;

        var result = Read("Unicode.cs", source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(result.Symbols.Select(s => (s.Kind, s.Name, s.Depth)), Is.EqualTo(new[]
            {
                (DocumentSymbolKind.Struct, "@class", 0),
                (DocumentSymbolKind.Method, "@method", 1)
            }));
        });
        var method = result.Symbols[1];
        Assert.That(source.Substring((int)method.Range.Offset, (int)method.Range.Length), Is.EqualTo("@method"));
        Assert.That(method.Range.Start.Line, Is.EqualTo(6));
    }

    [Test]
    public void ReadsCppTypesMethodsOutOfLineFunctionsAliasesAndExcludesVariablesAndMacros()
    {
        const string source = """
            #define IGNORE_MACRO 1
            namespace engine {
            int globalVar = 0;
            using Size = unsigned long;
            typedef int (*Handler)(int);

            void PrototypeOnly();

            class Widget {
            public:
                int value;
                Widget() = default;
                ~Widget() {}
                void Draw();
                struct Inner {
                    void Touch() {}
                };
            };

            union Data { int a; float b; };
            enum class State { Ready };

            void Widget::Draw() {
                int local = 42;
            }
            }
            """;

        var cppResult = Read("Widget.cpp", source);
        Assert.Multiple(() =>
        {
            Assert.That(cppResult.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(cppResult.Symbols.Select(s => (s.Kind, s.Name, s.Depth, s.Qualifier)), Is.EqualTo(new[]
            {
                (DocumentSymbolKind.Alias, "Size", 0, "engine"),
                (DocumentSymbolKind.Alias, "Handler", 0, "engine"),
                (DocumentSymbolKind.Class, "Widget", 0, "engine"),
                (DocumentSymbolKind.Constructor, "Widget", 1, "engine::Widget"),
                (DocumentSymbolKind.Method, "~Widget", 1, "engine::Widget"),
                (DocumentSymbolKind.Method, "Draw", 1, "engine::Widget"),
                (DocumentSymbolKind.Struct, "Inner", 1, "engine::Widget"),
                (DocumentSymbolKind.Method, "Touch", 2, "engine::Widget::Inner"),
                (DocumentSymbolKind.Union, "Data", 0, "engine"),
                (DocumentSymbolKind.Enum, "State", 0, "engine"),
                (DocumentSymbolKind.Function, "Draw", 0, "engine::Widget")
            }));
        });

        var headerResult = Read("Widget.hpp", source);
        Assert.That(headerResult.Symbols.Any(s => s.Kind == DocumentSymbolKind.Function && s.Name == "PrototypeOnly"), Is.True);
        Assert.That(cppResult.Symbols.Any(s => s.Name == "PrototypeOnly"), Is.False);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("README.md")]
    [TestCase("notes.txt")]
    public void ReturnsUnsupportedForNonCSharpAndNonCppPaths(string? path)
    {
        var result = Read(path, "class Ignored {}");
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Unsupported));
            Assert.That(result.Symbols, Is.Empty);
        });
    }

    [Test]
    public void ReturnsEmptySuccessForEmptyOrCommentOnlyFiles()
    {
        Assert.Multiple(() =>
        {
            var empty = Read("Empty.cs", "");
            Assert.That(empty.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(empty.Symbols, Is.Empty);

            var comments = Read("Comments.cpp", "// comment\n/* block */\n");
            Assert.That(comments.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(comments.Symbols, Is.Empty);
        });
    }

    [Test]
    public void ReturnsIncompleteWithCollectedSymbolsForUnclosedSyntax()
    {
        var cs = Read("Broken.cs", "class First { void Ok() {} }\nclass Second { void Unclosed() {");
        var cpp = Read("Broken.cpp", "void Ok() {}\nvoid Broken() { /* unclosed");
        Assert.Multiple(() =>
        {
            Assert.That(cs.Status, Is.EqualTo(DocumentSymbolStatus.Incomplete));
            Assert.That(cs.Symbols.Select(s => s.Name), Is.EqualTo(new[] { "First", "Ok", "Second", "Unclosed" }));
            Assert.That(cpp.Status, Is.EqualTo(DocumentSymbolStatus.Incomplete));
            Assert.That(cpp.Symbols.Select(s => s.Name), Is.EqualTo(new[] { "Ok", "Broken" }));
        });
    }

    [Test]
    public void CharacterAndSymbolLimitsAreInclusiveAndReportOverflow()
    {
        const string item = "class C {}\n";
        var atCharLimit = item.PadRight(DocumentSymbolScanner.MaximumChars);
        var atLimitResult = Read("Limit.cs", atCharLimit);
        var overCharResult = Read("Limit.cs", atCharLimit + " ");
        Assert.Multiple(() =>
        {
            Assert.That(atLimitResult.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(atLimitResult.Symbols, Has.Length.EqualTo(1));
            Assert.That(overCharResult.Status, Is.EqualTo(DocumentSymbolStatus.TooLarge));
            Assert.That(overCharResult.Symbols, Is.Empty);
        });

        var exactMaxSymbols = string.Concat(Enumerable.Repeat(item, DocumentSymbolScanner.MaximumSymbols));
        var exactResult = Read("Max.cs", exactMaxSymbols);
        var overflowResult = Read("Max.cs", exactMaxSymbols + item);
        Assert.Multiple(() =>
        {
            Assert.That(exactResult.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(exactResult.Symbols, Has.Length.EqualTo(DocumentSymbolScanner.MaximumSymbols));
            Assert.That(overflowResult.Status, Is.EqualTo(DocumentSymbolStatus.LimitReached));
            Assert.That(overflowResult.Symbols, Has.Length.EqualTo(DocumentSymbolScanner.MaximumSymbols));
        });
    }

    [Test]
    public void CppSymbolLimitReportsLimitReachedAndCapsCount()
    {
        const string fn = "void F(){}\n";
        var exact = string.Concat(Enumerable.Repeat(fn, DocumentSymbolScanner.MaximumSymbols));
        var exactResult = Read("Max.cpp", exact);
        var overflowResult = Read("Max.cpp", exact + fn);
        Assert.Multiple(() =>
        {
            Assert.That(exactResult.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(exactResult.Symbols, Has.Length.EqualTo(DocumentSymbolScanner.MaximumSymbols));
            Assert.That(overflowResult.Status, Is.EqualTo(DocumentSymbolStatus.LimitReached));
            Assert.That(overflowResult.Symbols, Has.Length.EqualTo(DocumentSymbolScanner.MaximumSymbols));
        });
    }

    [Test]
    public void ComputesCSharpBodyLineCountsForBlocksExpressionsNestedBlocksAndSkipsTypesAndDeclarations()
    {
        const string source = """
            using System;

            namespace Sample;

            public delegate void ActionDelegate();

            public class Calculator
            {
                [Obsolete]
                [System.Diagnostics.DebuggerStepThrough]
                public Calculator(
                    int seed)
                {
                    if (seed > 0)
                    {
                        void LocalHelper()
                        {
                            seed++;
                        }
                        LocalHelper();
                    }
                }

                public Calculator() => Console.WriteLine();

                public int MultiLineExpression(
                    int a,
                    int b)
                    => a
                    + b;

                public int SingleLine() { return 1; }
                public int SingleArrow() => 42;
                public partial void NoBody();
            }

            public interface IWorker
            {
                void Execute();
            }
            """;

        var result = Read("Metrics.cs", source);
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(result.Symbols.Select(s => (s.Kind, s.Name, s.LineCount)), Is.EqualTo(new[]
            {
                (DocumentSymbolKind.Delegate, "ActionDelegate", (int?)null),
                (DocumentSymbolKind.Class, "Calculator", (int?)null),
                (DocumentSymbolKind.Constructor, "Calculator", (int?)12),
                (DocumentSymbolKind.Constructor, "Calculator", (int?)1),
                (DocumentSymbolKind.Method, "MultiLineExpression", (int?)5),
                (DocumentSymbolKind.Method, "SingleLine", (int?)1),
                (DocumentSymbolKind.Method, "SingleArrow", (int?)1),
                (DocumentSymbolKind.Method, "NoBody", (int?)null),
                (DocumentSymbolKind.Interface, "IWorker", (int?)null),
                (DocumentSymbolKind.Method, "Execute", (int?)null)
            }));
        });
    }

    [Test]
    public void ComputesCppBodyLineCountsForFunctionsConstructorsInitializersAndSkipsPrototypes()
    {
        const string source = """
            struct Box {
                Box() = default;
                ~Box() = delete;
                Box(int v)
                    : _value{v}
                {
                    if (v > 0) {
                        _value++;
                    }
                }
                int Get() const;
            };

            static int
            Compute(int x)
            {
                for (int i = 0; i < x; ++i) {
                    x += i;
                }
                return x;
            }

            void InlineOne() {}
            """;

        var result = Read("Metrics.cpp", source);
        var headerResult = Read("Metrics.h", "void Proto();\nvoid Impl() {\n    Proto();\n}\n");
        Assert.Multiple(() =>
        {
            Assert.That(result.Status, Is.EqualTo(DocumentSymbolStatus.Success));
            Assert.That(result.Symbols.Select(s => (s.Kind, s.Name, s.LineCount)), Is.EqualTo(new[]
            {
                (DocumentSymbolKind.Struct, "Box", (int?)null),
                (DocumentSymbolKind.Constructor, "Box", (int?)null),
                (DocumentSymbolKind.Method, "~Box", (int?)null),
                (DocumentSymbolKind.Constructor, "Box", (int?)7),
                (DocumentSymbolKind.Method, "Get", (int?)null),
                (DocumentSymbolKind.Function, "Compute", (int?)7),
                (DocumentSymbolKind.Function, "InlineOne", (int?)1)
            }));
            Assert.That(headerResult.Symbols.Select(s => (s.Name, s.LineCount)), Is.EqualTo(new[]
            {
                ("Proto", (int?)null),
                ("Impl", (int?)3)
            }));
        });
    }

    [Test]
    public void LeavesLineCountNullForUnclosedBodiesAndClampsLineCountBoundaries()
    {
        var cs = Read("Unclosed.cs", "class A { void Done() {\n}\nvoid Open() {\nint x = 1;");
        var cpp = Read("Unclosed.cpp", "void Done() {\n}\nvoid Open() {\nint x = 1;");
        Assert.Multiple(() =>
        {
            Assert.That(cs.Status, Is.EqualTo(DocumentSymbolStatus.Incomplete));
            Assert.That(cs.Symbols.Select(s => (s.Name, s.LineCount)), Is.EqualTo(new[]
            {
                ("A", (int?)null),
                ("Done", (int?)2),
                ("Open", (int?)null)
            }));
            Assert.That(cpp.Status, Is.EqualTo(DocumentSymbolStatus.Incomplete));
            Assert.That(cpp.Symbols.Select(s => (s.Name, s.LineCount)), Is.EqualTo(new[]
            {
                ("Done", (int?)2),
                ("Open", (int?)null)
            }));
            Assert.That(DocumentSymbolScanner.ComputeLineCount(10, 5), Is.EqualTo(1));
            Assert.That(DocumentSymbolScanner.ComputeLineCount(10, 10), Is.EqualTo(1));
            Assert.That(DocumentSymbolScanner.ComputeLineCount(1, 5_000_000_000L), Is.EqualTo(int.MaxValue));
        });
    }

    [Test]
    public void CancellationPropagates()
    {
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        Assert.Throws<OperationCanceledException>(() => Read("Cancel.cs", "class A {}", cts.Token));
    }

    private static DocumentSymbolScanResult Read(string? path, string text, CancellationToken ct = default)
    {
        using var lease = new DocumentReadLease(new StringTextSource(text), static () => { });
        return DocumentSymbolScanner.Read(path, lease, ct);
    }
}
