import katex from 'katex'
import MarkdownIt from 'markdown-it'
import type { StateBlock as MdBlockState, StateInline as MdInlineState } from 'markdown-it'

/**
 * 预处理 LaTeX 数学公式文本：
 * 1. 自动转义未被转义的百分号（如 0.05%、100% -> 0.05\%、100\%）
 *    在标准 LaTeX 中，% 是行注释符（Comment Character）；
 *    若 LLM 生成类似 \frac{0.004745}{0.05%} = ... 时未加反斜杠，
 *    KaTeX 会将 % 之后的所有内容当作注释丢弃，导致花括号丢失并报错：
 *    "Unexpected end of input in a macro argument, expected '}' at end of input"
 * 2. 规整中文全角常见符号（如全角空格转为 \quad，全角逗号/分号规整）
 */
function preprocessLatex(raw: string): string {
  if (!raw) return ''
  let code = raw

  // 1. 将未转义的百分号 % 转义为 \%（排除前面已有奇数个反斜杠转义的情况）
  // 匹配非反斜杠结尾处紧邻的 %，或者字符串开头的 %
  code = code.replace(/(^|[^\\])(?:\\\\)*%/g, (match) => {
    // 若匹配项以 % 结尾，将其替换为保留前导字符 + \%
    return match.slice(0, -1) + '\\%'
  })

  // 2. 全角空格转为 LaTeX 间距 \quad
  code = code.replace(/　/g, '\\quad ')

  return code
}

/**
 * 给 markdown-it 挂载 KaTeX 数学渲染（与聊天/markdown 预览共用）：
 * - 块级公式：独占一行的 $$...$$（可跨多行），输出 <div class="math-block">
 * - 行内公式：$...$
 * 防御规则（避免误伤普通文本）：
 * - $$ 后无内容 / 首尾空白 / 含换行 → 不渲染，保持原文
 * - 普通美元符号（如 "$5"、价格区间）不受影响
 * - 转义 \$ 由 markdown-it 的 escape 规则先行消费，输出字面 $
 * - 渲染失败（throwOnError:false 已兜底）仍回退为代码块显示原文
 */
export function installMarkdownMath(md: InstanceType<typeof MarkdownIt>): void {
  // ---------------- 块级 $$...$$ ----------------
  md.block.ruler.before('fence', 'katex_block', (state: MdBlockState, startLine: number, endLine: number, silent: boolean) => {
    const startPos = state.bMarks[startLine] + state.tShift[startLine]
    const maxPos = state.eMarks[startLine]
    if (startPos + 2 > maxPos) return false
    if (state.src.charCodeAt(startPos) !== 0x24 /* $ */) return false
    if (state.src.charCodeAt(startPos + 1) !== 0x24 /* $ */) return false
    if (state.src.charCodeAt(startPos + 2) === 0x24 /* $ */) return false // $$$ 不按数学处理

    const contentStart = startPos + 2
    let content: string
    let endLineIdx: number

    // 同一行闭合：$$ ... $$（该行 $$ 之后不允许再有非空内容，避免误吞文字）
    const sameLineClose = state.src.indexOf('$$', contentStart)
    if (sameLineClose !== -1 && sameLineClose <= maxPos) {
      const inline = state.src.slice(contentStart, sameLineClose)
      const after = state.src.slice(sameLineClose + 2, maxPos).trim()
      if (!inline.trim() || after.length > 0) return false
      content = inline.trim()
      endLineIdx = startLine
    } else {
      // 多行：逐行累积，直到某行出现闭合 $$
      const buf: string[] = []
      let closeLine = -1
      for (let line = startLine + 1; line < endLine; line++) {
        const bpos = state.bMarks[line] + state.tShift[line]
        const epos = state.eMarks[line]
        const lineText = state.src.slice(bpos, epos)
        const lineClose = lineText.indexOf('$$')
        if (lineClose >= 0) {
          buf.push(lineText.slice(0, lineClose))
          closeLine = line
          break
        }
        buf.push(lineText)
      }
      if (closeLine === -1) return false
      content = buf.join('\n').trim()
      if (!content) return false
      endLineIdx = closeLine
    }

    if (silent) return true
    const token = state.push('katex_block', 'katex', 0)
    token.content = content
    token.map = [startLine, endLineIdx]
    state.line = endLineIdx + 1
    return true
  })

  // ---------------- 行内 $$...$$ 容错兜底 ----------------
  // 当块级解析器因为上方缺少空行、处于列表项中、或者行尾紧跟标点符号而未命中时，
  // 行内规则作为兜底接管成对的 $$...$$，并以 displayMode 渲染为块级公式，彻底消除公式被原样暴露的问题。
  md.inline.ruler.after('escape', 'katex_inline_block', (state: MdInlineState, silent: boolean) => {
    const start = state.pos
    if (state.src.charCodeAt(start) !== 0x24 /* $ */) return false
    if (state.src.charCodeAt(start + 1) !== 0x24 /* $ */) return false
    if (state.src.charCodeAt(start + 2) === 0x24 /* $ */) return false // $$$ 跳过

    // 寻找下一个未转义的闭合 $$
    let close = -1
    for (let i = start + 2; i < state.src.length - 1; i++) {
      if (state.src.charCodeAt(i) === 0x24 && state.src.charCodeAt(i + 1) === 0x24) {
        let backslashes = 0
        for (let j = i - 1; j >= 0 && state.src.charCodeAt(j) === 0x5c /* \ */; j--) backslashes++
        if (backslashes % 2 === 0) {
          close = i
          break
        }
      }
    }
    if (close === -1) return false

    const content = state.src.slice(start + 2, close).trim()
    if (!content) return false

    if (!silent) {
      const token = state.push('katex_block', 'katex', 0)
      token.content = content
      token.markup = '$$'
    }
    state.pos = close + 2
    return true
  })

  // ---------------- 行内 $...$ ----------------
  md.inline.ruler.after('katex_inline_block', 'katex_inline', (state: MdInlineState, silent: boolean) => {
    const start = state.pos
    if (state.src.charCodeAt(start) !== 0x24 /* $ */) return false
    if (start > 0 && state.src.charCodeAt(start - 1) === 0x24 /* $ */) return false // 紧邻的第二个 $：$$ 标记的一部分
    if (state.src.charCodeAt(start + 1) === 0x24 /* $ */) return false // 留给块级或行内块级兜底

    // 找未被奇数个反斜杠转义的闭合 $
    let close = -1
    for (let i = start + 1; i < state.src.length; i++) {
      if (state.src.charCodeAt(i) !== 0x24) continue
      let backslashes = 0
      for (let j = i - 1; j >= 0 && state.src.charCodeAt(j) === 0x5c /* \ */; j--) backslashes++
      if (backslashes % 2 === 0) {
        close = i
        break
      }
    }
    if (close === -1) return false

    const content = state.src.slice(start + 1, close)
    // 防御：空 / 首尾空白 / 含换行 / 含块级标记 → 不当作数学，保持原文
    if (!content || content.startsWith(' ') || content.endsWith(' ') || content.includes('\n') || content.includes('$$')) {
      return false
    }
    // 以反斜杠结尾（如 \ 与闭合并行）→ 多半是普通用法，跳过
    if (content.endsWith('\\')) return false

    // 关键：silent 模式（markdown-it 在链接标号扫描 parseLinkLabel → skipToken、
    // 以及嵌套前瞻时以 silent 调用行内规则）也必须推进 state.pos；
    // 否则命中 $...$ 却原地返回 true，markdown-it 会抛
    // “inline rule didn't increment state.pos”，导致消息渲染崩溃。
    if (!silent) {
      const token = state.push('katex_inline', 'katex', 0)
      token.content = content
      token.markup = '$'
    }
    state.pos = close + 1
    return true
  })

  // ---------------- Renderer ----------------
  md.renderer.rules.katex_block = (tokens, idx) => {
    const body = safeRender(tokens[idx].content, true, md)
    return `<div class="math-block">${body}</div>\n`
  }
  md.renderer.rules.katex_inline = (tokens, idx) => safeRender(tokens[idx].content, false, md)
}

function safeRender(code: string, displayMode: boolean, md: InstanceType<typeof MarkdownIt>): string {
  const processed = preprocessLatex(code)
  try {
    return katex.renderToString(processed, { displayMode, throwOnError: false, strict: 'ignore' })
  } catch {
    // 极端情况兜底：回退为带边框的原文（保持可读、无 XSS：内容已转义）
    const raw = displayMode ? `$$\n${code}\n$$` : `$${code}$`
    return `<code class="math-fallback">${md.utils.escapeHtml(raw)}</code>`
  }
}
