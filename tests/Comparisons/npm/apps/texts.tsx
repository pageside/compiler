import hljs from 'highlight.js'
import { marked } from 'marked'
import Markdown from 'react-markdown'
import { renderToString } from 'react-dom/server.browser'

const text = `# Title with \`code\` and *more*

A [link](https://example.com "Title"), <b>html</b>, ![image](/a.png) and https://example.com/auto. Å ä ö &amp; 😀\\
next line  
and one more

1. One
2. Two
   - [x] In it
   - *a **b** c*

> Quote
> over lines

| a | b |
| --- | :-: |
| 1 | 2 |

\`\`\`ts
const a: number = 1 // <b>
\`\`\`

---
Setext
======
`
const samples: Record<string, string> = {
  typescript: 'export abstract class A<T extends object = {}> extends B implements C { @d() private readonly x?: `a${number}`; async *f() { return /a[/]b/gi.exec(`${1n}`) } }',
  csharp: 'public record struct A(int X) { /// <summary>x</summary>\n  public string? B => $"{X:N2} {{" + @"c:\\"; [Obsolete] async Task C() => await foreach (var a in b) { } }',
  css: '@media (width >= 40em) { .a:not(.b)::before { color: #ff0; margin: calc(1px + 2%) !important } }',
  python: 'def f(a: int = 0b11, *b, **c) -> str:\n  """Doc"""\n  return f"{a!r:>{b}}" if a else r"\\d"  # x',
  xml: '<!doctype html><a href="x" data-b=\'c\'><!-- d --><script>let a = "</b>"</script><style>a{b:c}</style></a>',
  sql: "select a.*, count(*) from b a where c like 'x''y' group by 1 having sum(d) > 1.5e3 -- e",
  bash: 'for f in *.txt; do echo "${f%.txt}" | sed -e \'s/a/b/\' > "$HOME/$(date +%F)"; done # x',
  json: '{ "a": [1, -2.5e3, true, null], "b\\n": {} }',
}

html = marked.parse(text, { async: false }) + marked.parse(text, { async: false, gfm: false, breaks: true })
  + renderToString(<Markdown components={{ a: ({ node, ...rest }) => <a target="_blank" {...rest} /> }}>{text}</Markdown>)
  + Object.entries(samples).map(([language, code]) => hljs.highlight(code, { language }).value).join('\n')
  + hljs.listLanguages().map(language => hljs.highlight(Object.values(samples).join('\n'), { language, ignoreIllegals: true }).value).join('\n')
