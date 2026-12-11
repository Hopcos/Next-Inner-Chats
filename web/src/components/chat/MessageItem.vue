<script setup lang="ts">
import { computed, nextTick, onMounted, onUnmounted, ref, watch } from 'vue'
import { useI18n } from 'vue-i18n'
import MarkdownIt from 'markdown-it'
import mermaid from 'mermaid'
import type { ToolCard as ToolCardModel, UiMessage } from '@/kernel/plugins'
import ToolCard from '@/components/chat/ToolCard.vue'
import ImageViewer from '@/components/chat/ImageViewer.vue'
import TeamPanel from '@/components/chat/TeamPanel.vue'
import NcIcon from '@/components/ui/NcIcon.vue'
import { kernel } from '@/kernel'
import { copyText } from '@/utils/clipboard'
import { tokenStore } from '@/api/http'
import { captureElementToPng, downloadBlob, stamp } from '@/utils/capture'
import { installMarkdownMath } from '@/utils/markdownMath'
import { canFormat, formatCode, highlightCode, hljs } from '@/utils/codeBlock'
import 'katex/dist/katex.min.css'

const props = defineProps<{ message: UiMessage }>()

const emit = defineEmits<{ regenerate: [messageId: string]; remove: [message: UiMessage]; favorite: [message: UiMessage] }>()

const { t } = useI18n()
const thinkingOpen = ref(false)

const isAssistant = computed(() => props.message.role === 'assistant')

/** 团队协作消息（roundsJson 团队形态 → teamRounds；渲染 TeamPanel + 最终正文） */
const isTeamMessage = computed(() => (props.message.teamRounds?.length ?? 0) > 0)

/** 图片可显示源（与 message.images 一一对应）：持久化 url 经鉴权 fetch → blob objectURL；内存 pending 直接 base64 data-url */
const loadedSrcs = ref<string[]>([])
watch(
  () => props.message.images,
  async (imgs) => {
    const items = imgs ?? []
    const srcs: string[] = []
    for (let i = 0; i < items.length; i++) {
      const x = items[i]
      if (x.url) {
        try {
          const res = await fetch(x.url, {
            headers: tokenStore.get() ? { Authorization: `Bearer ${tokenStore.get()}` } : {},
          })
          srcs.push(res.ok ? URL.createObjectURL(await res.blob()) : '')
        } catch {
          srcs.push('')
        }
      } else {
        srcs.push(`data:${x.mimeType || 'image/png'};base64,${x.base64 ?? ''}`)
      }
    }
    loadedSrcs.value.forEach((u) => {
      if (u.startsWith('blob:')) URL.revokeObjectURL(u)
    })
    loadedSrcs.value = srcs
  },
  { immediate: true },
)
/** 图片全屏查看器图源（与消息图片顺序一致） */
const previewSrcList = computed(() => [...loadedSrcs.value])
/** 与图源一一对应的"可复制"链接（原始持久化 url 或 data: URI），供查看器复制回退使用 */
const previewLinks = computed(() =>
  (props.message.images ?? []).map((x) => x.url || `data:${x.mimeType || 'image/png'};base64,${x.base64 ?? ''}`),
)
/** 全屏查看器当前图片索引（-1 = 关闭） */
const viewerIndex = ref(-1)
function openViewer(i: number) {
  if (loadedSrcs.value[i]) viewerIndex.value = i
}

interface MermaidView {
  scale: number
  panX: number
  panY: number
  dragging: boolean
  showingSource: boolean
  source: string
}
const mermaidViews = new Map<HTMLDivElement, MermaidView>()

/** Mermaid 全屏查看器状态 */
const mermaidViewerOpen = ref(false)
const mermaidViewerSvgHtml = ref('')
const mermaidViewerScale = ref(1)
const mermaidViewerTx = ref(0)
const mermaidViewerTy = ref(0)
const mermaidViewerDragging = ref(false)
const mermaidViewerStart = { x: 0, y: 0 }
/** 按视口等比适配后的图尺寸（px）：让全屏首屏即铺满可视区，而不是保持 mermaid 原始小尺寸 */
const mermaidViewerFit = ref<{ w: number; h: number }>({ w: 0, h: 0 })

/** 从 SVG 标记里取原始宽高（优先 viewBox，其次 width/height 属性） */
function readSvgSize(svgHtml: string): { w: number; h: number } {
  const vb = /viewBox="([^"]+)"/i.exec(svgHtml)
  if (vb) {
    const parts = vb[1].trim().split(/[\s,]+/).map(Number)
    if (parts.length === 4 && parts[2] > 0 && parts[3] > 0) return { w: parts[2], h: parts[3] }
  }
  const w = /\swidth="([\d.]+)"/i.exec(svgHtml)
  const h = /\sheight="([\d.]+)"/i.exec(svgHtml)
  if (w && h) return { w: Number(w[1]), h: Number(h[1]) }
  return { w: 0, h: 0 }
}

/** 等比适配到 92% 视口宽 / 80% 视口高 */
function fitMermaidViewer(svgHtml: string) {
  const size = readSvgSize(svgHtml)
  if (!size.w || !size.h) {
    mermaidViewerFit.value = { w: 0, h: 0 }
    return
  }
  const availW = Math.max(320, window.innerWidth * 0.92)
  const availH = Math.max(240, window.innerHeight * 0.8)
  const k = Math.min(availW / size.w, availH / size.h)
  mermaidViewerFit.value = { w: Math.round(size.w * k), h: Math.round(size.h * k) }
}

/** mermaid 会在根 <svg> 上写死 style（如 max-width）/width/height；全屏时移除，交由容器尺寸控制 */
function stripSvgRootSize(svgHtml: string): string {
  return svgHtml
    .replace(/(<svg\b[^>]*?)\sstyle="[^"]*"/i, '$1')
    .replace(/(<svg\b[^>]*?)\swidth="[^"]*"/i, '$1')
    .replace(/(<svg\b[^>]*?)\sheight="[^"]*"/i, '$1')
}

function openMermaidViewer(svgHtml: string) {
  const cleaned = stripSvgRootSize(svgHtml)
  mermaidViewerSvgHtml.value = cleaned
  mermaidViewerScale.value = 1
  mermaidViewerTx.value = 0
  mermaidViewerTy.value = 0
  mermaidViewerDragging.value = false
  mermaidViewerMoved = false
  fitMermaidViewer(cleaned)
  mermaidViewerOpen.value = true
}

function closeMermaidViewer() {
  mermaidViewerOpen.value = false
}

function zoomMermaidViewer(dir: number) {
  mermaidViewerScale.value = Math.min(8, Math.max(0.1, mermaidViewerScale.value * (1 + dir * 0.2)))
}

function resetMermaidViewer() {
  mermaidViewerScale.value = 1
  mermaidViewerTx.value = 0
  mermaidViewerTy.value = 0
}

function onMermaidViewerWheel(e: WheelEvent) {
  zoomMermaidViewer(e.deltaY < 0 ? 1 : -1)
}

/** 拖拽位移超过该像素数后，抬起指针不再视为“点击背景关闭” */
let mermaidViewerMoved = false
const MERMAID_DRAG_CLICK_TOLERANCE = 4

function onMermaidViewerPointerDown(e: PointerEvent) {
  if ((e.target as HTMLElement).closest('.iv-toolbar')) return
  mermaidViewerDragging.value = true
  mermaidViewerMoved = false
  mermaidViewerStart.x = e.clientX - mermaidViewerTx.value
  mermaidViewerStart.y = e.clientY - mermaidViewerTy.value
  ;(e.currentTarget as HTMLElement).setPointerCapture?.(e.pointerId)
}

function onMermaidViewerPointerMove(e: PointerEvent) {
  if (!mermaidViewerDragging.value) return
  const nx = e.clientX - mermaidViewerStart.x
  const ny = e.clientY - mermaidViewerStart.y
  if (Math.abs(nx - mermaidViewerTx.value) > MERMAID_DRAG_CLICK_TOLERANCE || Math.abs(ny - mermaidViewerTy.value) > MERMAID_DRAG_CLICK_TOLERANCE) {
    mermaidViewerMoved = true
  }
  mermaidViewerTx.value = nx
  mermaidViewerTy.value = ny
}

function onMermaidViewerPointerUp(e: PointerEvent) {
  if (!mermaidViewerDragging.value) return
  mermaidViewerDragging.value = false
  ;(e.currentTarget as HTMLElement).releasePointerCapture?.(e.pointerId)
}

/** 点击查看器背景（非拖拽、非图内区域）关闭浮层 */
function onMermaidViewerClick(e: MouseEvent) {
  if ((e.target as HTMLElement).closest('.iv-toolbar')) return
  if (mermaidViewerMoved) return
  const host = e.currentTarget as HTMLElement | null
  const content = host?.querySelector<HTMLElement>('.mermaid-viewer-content')
  const target = content?.querySelector('svg') ?? content
  const box = target?.getBoundingClientRect()
  // 点击落在图（或图容器）内部时不关闭，只有点到四周留白才关闭
  if (box && e.clientX >= box.left && e.clientX <= box.right && e.clientY >= box.top && e.clientY <= box.bottom) return
  closeMermaidViewer()
}

/** ESC 关闭全屏查看器（仅在全屏浮层打开时生效） */
function onMermaidViewerKeydown(e: KeyboardEvent) {
  if (!mermaidViewerOpen.value) return
  if (e.key === 'Escape') {
    e.preventDefault()
    closeMermaidViewer()
  }
}

/** 视口尺寸变化时重新等比适配（浮层打开期间） */
function onMermaidViewerResize() {
  if (mermaidViewerOpen.value && mermaidViewerSvgHtml.value) fitMermaidViewer(mermaidViewerSvgHtml.value)
}
const streamingNow = computed(() => props.message.status === 'sending')

// 话题操作按钮：消息就绪（非流式）时显示 —— 提问（复制/删除）、回答（复制/重新生成/删除）
const actionReady = computed(() => props.message.status !== 'sending')

async function copyContent() {
  const text = props.message.content || ''
  if (await copyText(text)) {
    kernel.notify.success(t('chat.copied'))
  } else {
    kernel.notify.warning(t('chat.copyFailed'))
  }
}

// ---- Token 使用情况浮窗明细 ----
const usageStats = computed(() => {
  const u = props.message.usage
  if (!u) return null
  const reasoning = u.reasoningTokens > 0 ? u.reasoningTokens : null
  const generated = reasoning != null ? Math.max(0, u.completionTokens - reasoning) : u.completionTokens
  // 响应速度 = 输出 Tokens（含推理）÷ 总耗时（秒）
  const speed = u.completionTokens > 0 && u.totalMs > 0 ? (u.completionTokens / (u.totalMs / 1000)).toFixed(1) : null
  const rows: { label: string; value: string }[] = [
    { label: t('chat.tokenInput'), value: String(u.promptTokens) },
    { label: t('chat.tokenOutput'), value: String(u.completionTokens) },
  ]
  if (u.cacheTokens > 0) rows.push({ label: t('chat.tokenCacheHit'), value: String(u.cacheTokens) })
  if (reasoning != null) {
    rows.push({ label: t('chat.tokenReasoning'), value: String(reasoning) })
    // 生成 Tokens = 输出 − 推理：仅在思考模式下有区分意义（非思考时输出=生成，不重复展示）
    rows.push({ label: t('chat.tokenGenerated'), value: String(generated) })
  }
  if (speed != null) rows.push({ label: t('chat.tokenSpeed'), value: `${speed} tok/s` })
  if (u.ttftMs > 0) rows.push({ label: t('chat.tokenTtft'), value: `${u.ttftMs} ms` })
  if (u.totalMs > 0) rows.push({ label: t('chat.tokenTotal'), value: `${u.totalMs} ms` })
  if (props.message.model) rows.push({ label: t('chat.tokenModel'), value: props.message.model })
  if (u.rounds > 1) rows.push({ label: t('chat.tokenRounds'), value: String(u.rounds) })
  if (u.tools > 0) rows.push({ label: t('chat.tokenTools'), value: String(u.tools) })
  if (u.subAgentCount > 0) rows.push({ label: t('chat.tokenSubAgents'), value: String(u.subAgentCount) })
  if (u.subAgentInputTokens > 0 || u.subAgentOutputTokens > 0) {
    rows.push({ label: t('chat.tokenSubTokens'), value: `↑${u.subAgentInputTokens} ↓${u.subAgentOutputTokens}` })
  }
  if (u.plannerInputTokens > 0 || u.plannerOutputTokens > 0) {
    rows.push({ label: t('chat.tokenPlanner'), value: `↑${u.plannerInputTokens} ↓${u.plannerOutputTokens}` })
  }
  if (u.cost > 0) rows.push({ label: t('chat.tokenCost'), value: '$' + u.cost.toFixed(4) })
  return rows
})

// ---- 回答生成图片下载 ----
const bubbleRef = ref<HTMLElement | null>(null)
const downloading = ref(false)

async function downloadImage() {
  const el = bubbleRef.value
  if (!el || downloading.value) return
  downloading.value = true
  try {
    const blob = await captureElementToPng(el)
    if (!blob) {
      kernel.notify.warning(t('chat.downloadFailed'))
      return
    }
    downloadBlob(blob, `answer-${stamp()}.png`)
    kernel.notify.success(t('chat.downloadOk'))
  } finally {
    downloading.value = false
  }
}

const statusText = computed<Record<string, string>>(() => ({
  sending: t('chat.thinking'),
  stopped: t('chat.stoppedShort'),
  failed: t('chat.failedShort'),
  complete: '',
}))

const showingThinking = computed(
  () => props.message.thinkingOpen || (props.message.status === 'sending' && !props.message.content),
)

// ------- 打字机（不依赖 Vue 批处理时序）：独立定时器逐字揭示 -------
// 每 32ms 无条件采样一次内容并向前推进游标。因此无论后端/事件是逐块到达、
// 一次性整批到达、还是组件挂载时内容已完整，都必然以“逐字输出”呈现；
// 仅历史/重放消息（live=false）跳过打字机直接全量。
const textShown = ref(props.message.live ? 0 : props.message.content.length)
const thinkShown = ref(props.message.live ? 0 : props.message.reasoning.length)
let revealTimer: number | undefined
let revealSettled = !props.message.live

const revealSpeed = 6 // 每 32ms 揭示 6 个字符（~190 字/秒）

function tick() {
  if (revealSettled) return
  const m = props.message
  if (!m.live) {
    textShown.value = m.content.length
    thinkShown.value = m.reasoning.length
    revealSettled = true
    return
  }
  if (textShown.value < m.content.length) textShown.value = Math.min(m.content.length, textShown.value + revealSpeed)
  if (thinkShown.value < m.reasoning.length) thinkShown.value = Math.min(m.reasoning.length, thinkShown.value + revealSpeed)
}

revealTimer = window.setInterval(tick, 32)

// 全屏 Mermaid 查看器：ESC 关闭（常驻监听，内部仅在浮层打开时生效）
window.addEventListener('keydown', onMermaidViewerKeydown)
window.addEventListener('resize', onMermaidViewerResize)

onUnmounted(() => {
  window.clearInterval(revealTimer)
  window.removeEventListener('keydown', onMermaidViewerKeydown)
  window.removeEventListener('resize', onMermaidViewerResize)
  loadedSrcs.value.forEach((u) => {
    if (u.startsWith('blob:')) URL.revokeObjectURL(u)
  })
})

// 首 token 等待反馈（真实模型 TTFT 可能很长）：显示“思考中…N秒”
const waitSec = ref(0)
let waitTimer: number | undefined

watch(
  () => [props.message.status, props.message.content.length] as const,
  ([status, len]) => {
    if (status === 'sending' && len === 0) {
      waitSec.value = 0
      window.clearInterval(waitTimer)
      waitTimer = window.setInterval(() => waitSec.value++, 1000)
    } else {
      window.clearInterval(waitTimer)
    }
  },
  { immediate: true },
)

const showWait = computed(() => props.message.status === 'sending' && !props.message.content)

// 思考：进行中自动展开（完整展示全部推理）；结束后自动折叠回标题（点击可重新展开查看全部）
watch(
  () => props.message.thinkingOpen,
  (v) => {
    thinkingOpen.value = v
  },
)

// 思考进行中实时滚动到底（保证“所有思考过程”持续可见）
const thinkBodyRef = ref<HTMLElement | null>(null)
watch(
  () => [props.message.thinkingOpen, props.message.reasoning.length] as const,
  () => {
    if (props.message.thinkingOpen) {
      void nextTick(() => {
        const el = thinkBodyRef.value
        if (el) el.scrollTop = el.scrollHeight
      })
    }
  },
  { flush: 'post' },
)

// ---------------- Markdown + Mermaid 渲染 ----------------
// 打字机揭示期间显示纯文本（避免半截语法闪烁）；揭示完成后一次性渲染 Markdown，
// Mermaid 代码块经自定义 fence 输出 <pre class="mermaid">，由 mermaid.run 转成 SVG。

const md = new MarkdownIt({
  html: false, // 不渲染原始 HTML，防 XSS
  linkify: true,
  breaks: true,
})
installMarkdownMath(md) // 数学公式：块级 $$...$$ + 行内 $...$（KaTeX）

const defaultLinkOpen =
  md.renderer.rules.link_open ??
  ((tokens, idx, options, _env, self) => self.renderToken(tokens, idx, options))
md.renderer.rules.link_open = (tokens, idx, options, env, self) => {
  tokens[idx].attrSet('target', '_blank')
  tokens[idx].attrSet('rel', 'noopener noreferrer')
  return defaultLinkOpen(tokens, idx, options, env, self)
}

const defaultFence = md.renderer.rules.fence
md.renderer.rules.fence = (tokens, idx, options, env, self) => {
  const tok = tokens[idx]
  const info = (tok.info ?? '').trim().toLowerCase()
  if (info === 'mermaid' || info.startsWith('mermaid ')) {
    const rawB64 = encodeMermaidRaw(tok.content)
    return `<pre class="mermaid" data-raw="${rawB64}">${md.utils.escapeHtml(tok.content)}</pre>\n`
  }
  // 代码块增强：语言高亮 + 顶栏（语言标签 / 格式化·复制按钮）
  const lang = (tok.info ?? '').trim().split(/\s+/)[0].toLowerCase()
  const safeLang = lang.replace(/[^\w-]/g, '')
  const label = lang || 'text'
  const body = highlightCode(tok.content, lang)
  const formatBtn = canFormat(lang)
    ? `<button type="button" class="code-act" data-act="format" data-lang="${md.utils.escapeHtml(lang)}"><svg class="ca-ico" viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><path d="m21.6 4.6-2.2-2.2a1.2 1.2 0 0 0-1.7 0L2.4 17.7a1.2 1.2 0 0 0 0 1.7l2.2 2.2a1.2 1.2 0 0 0 1.7 0L21.6 6.3a1.2 1.2 0 0 0 0-1.7Z"/><path d="m14 7 3 3M5 6v4M19 14v4M10 2v2M7 8H3M21 16h-4M11 3H9"/></svg><span>${t('chat.formatCode')}</span></button>`
    : ''
  return (
    `<div class="code-wrap">` +
    `<div class="code-bar"><span class="code-lang">${md.utils.escapeHtml(label)}</span>` +
    `<span class="code-actions">${formatBtn}` +
    `<button type="button" class="code-act" data-act="copy" data-lang="${md.utils.escapeHtml(lang)}"><svg class="ca-ico" viewBox="0 0 24 24" width="13" height="13" fill="none" stroke="currentColor" stroke-width="1.8" stroke-linecap="round" stroke-linejoin="round" aria-hidden="true"><rect x="8" y="8" width="13" height="13" rx="2"/><path d="M4 16a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h10a2 2 0 0 1 2 2"/></svg><span>${t('chat.copyCode')}</span></button></span></div>` +
    `<pre><code class="language-${safeLang} hljs" data-lang="${md.utils.escapeHtml(lang)}">${body}</code></pre>` +
    `</div>\n`
  )
}

// ---------------- Mermaid 主题配色：跟随 NC 设计令牌，四套主题（极光/破晓/午夜/赛博）都清晰 ----------------
/** 原始源码 ↔ Base64（UTF-8 安全；浏览器里没有 Node 的 Buffer） */
function encodeMermaidRaw(text: string): string {
  try {
    return btoa(unescape(encodeURIComponent(text)))
  } catch {
    return ''
  }
}

function decodeMermaidRaw(raw?: string): string {
  if (!raw) return ''
  try {
    return decodeURIComponent(escape(atob(raw)))
  } catch {
    return ''
  }
}

/** 读取当前主题的设计令牌（CSS 变量）；空值/取不到时退回默认 */
function cssToken(name: string, fallback: string): string {
  try {
    const v = getComputedStyle(document.documentElement).getPropertyValue(name).trim()
    return v || fallback
  } catch {
    return fallback
  }
}

interface Rgba { r: number; g: number; b: number; a: number }

/** 用 canvas 把任意 CSS 颜色规范化成 rgba（支持 hex / rgb / rgba / 命名色 / 现代语法） */
let colorCtx: CanvasRenderingContext2D | null | undefined
function parseColor(input: string): Rgba | null {
  if (colorCtx === undefined) {
    try {
      colorCtx = document.createElement('canvas').getContext('2d')
    } catch {
      colorCtx = null
    }
  }
  if (!colorCtx) return null
  colorCtx.fillStyle = '#000000'
  colorCtx.fillStyle = input
  const v = String(colorCtx.fillStyle)
  if (v.startsWith('#')) {
    const hex = v.slice(1)
    const full = hex.length === 3 ? hex.split('').map((c) => c + c).join('') : hex.slice(0, 6)
    return { r: parseInt(full.slice(0, 2), 16), g: parseInt(full.slice(2, 4), 16), b: parseInt(full.slice(4, 6), 16), a: 1 }
  }
  const m = v.match(/rgba?\(([^)]+)\)/)
  if (!m) return null
  const p = m[1].split(/[,\s/]+/).map((x) => parseFloat(x)).filter((x) => !Number.isNaN(x))
  if (p.length < 3) return null
  return { r: p[0], g: p[1], b: p[2], a: p.length > 3 ? p[3] : 1 }
}

const rgbaCss = (c: Rgba): string =>
  `rgba(${Math.round(c.r)}, ${Math.round(c.g)}, ${Math.round(c.b)}, ${Math.round(c.a * 100) / 100})`

/** 不透明化：把半透明令牌压到画布色上，避免 mermaid（khroma）拿到带 alpha 的颜色后推导出脏色 */
function solidOn(color: string, canvas: Rgba, fallback: string): string {
  const c = parseColor(color) ?? parseColor(fallback)
  if (!c) return fallback
  const a = Math.min(1, Math.max(0, c.a))
  return rgbaCss({ r: c.r * a + canvas.r * (1 - a), g: c.g * a + canvas.g * (1 - a), b: c.b * a + canvas.b * (1 - a), a: 1 })
}

/** 按比例把 a 混向 b（ratio=1 全 a，0 全 b） */
function mixCss(a: string, b: string, ratio: number): string {
  const ca = parseColor(a)
  const cb = parseColor(b)
  if (!ca || !cb) return a
  return rgbaCss({ r: ca.r * ratio + cb.r * (1 - ratio), g: ca.g * ratio + cb.g * (1 - ratio), b: ca.b * ratio + cb.b * (1 - ratio), a: 1 })
}

/** 相对亮度（WCAG），用于判断当前主题深浅 */
function luminanceOf(c: Rgba): number {
  const f = (v: number) => {
    const s = v / 255
    return s <= 0.03928 ? s / 12.92 : Math.pow((s + 0.055) / 1.055, 2.4)
  }
  return 0.2126 * f(c.r) + 0.7152 * f(c.g) + 0.0722 * f(c.b)
}

/**
 * 生成并应用与当前主题匹配的 Mermaid 配色：
 * 画布 = surface-solid，节点 = 主色薄染、边框 = 主色、连线/箭头 = 次级文字色，
 * 标签底色 = 画布色（保证压在连线上也能读），子图/时序/注解/饼图同步映射。
 */
function applyMermaidTheme() {
  const canvasToken = cssToken('--nc-surface-solid', cssToken('--nc-bg', '#0b1220'))
  const canvasRgba = parseColor(canvasToken) ?? { r: 11, g: 18, b: 32, a: 1 }
  const canvas = rgbaCss({ ...canvasRgba, a: 1 })
  const dark = luminanceOf(canvasRgba) < 0.35

  const text = solidOn(cssToken('--nc-text', dark ? '#e6edf6' : '#0f172a'), canvasRgba, '#e6edf6')
  const textDim = solidOn(cssToken('--nc-text-dim', dark ? '#9aa8bc' : '#475569'), canvasRgba, '#9aa8bc')
  const textFaint = solidOn(cssToken('--nc-text-faint', dark ? '#7d8ca3' : '#64748b'), canvasRgba, '#7d8ca3')
  const primary = solidOn(cssToken('--nc-primary', '#2dd4bf'), canvasRgba, '#2dd4bf')
  const accent = solidOn(cssToken('--nc-accent', primary), canvasRgba, primary)
  const danger = solidOn(cssToken('--nc-danger', '#f87171'), canvasRgba, '#f87171')

  const nodeFill = mixCss(primary, canvas, dark ? 0.16 : 0.12)
  const nodeFillAlt = mixCss(accent, canvas, dark ? 0.16 : 0.12)
  const clusterFill = mixCss(text, canvas, dark ? 0.05 : 0.04)
  const fontFamily = (() => {
    try {
      return getComputedStyle(document.body).fontFamily || 'system-ui, sans-serif'
    } catch {
      return 'system-ui, sans-serif'
    }
  })()

  mermaid.initialize({
    startOnLoad: false,
    securityLevel: 'loose',
    theme: 'base',
    fontFamily,
    themeVariables: {
      darkMode: dark,
      background: canvas,
      fontFamily,
      fontSize: '14px',
      // 通用节点/连线
      textColor: text,
      primaryColor: nodeFill,
      primaryTextColor: text,
      primaryBorderColor: primary,
      secondaryColor: nodeFillAlt,
      secondaryTextColor: text,
      secondaryBorderColor: accent,
      tertiaryColor: clusterFill,
      tertiaryTextColor: text,
      tertiaryBorderColor: textFaint,
      mainBkg: nodeFill,
      nodeBorder: primary,
      nodeTextColor: text,
      lineColor: textDim, // 连线/箭头：在明暗主题下都 ≥3:1
      titleColor: text,
      edgeLabelBackground: canvas, // 连线上的文字底衬=画布色，避免与线条互相干扰
      labelBackgroundColor: canvas,
      labelTextColor: text,
      loopTextColor: text,
      // 子图
      clusterBkg: clusterFill,
      clusterBorder: textFaint,
      // 时序图
      actorBkg: nodeFill,
      actorBorder: primary,
      actorTextColor: text,
      actorLineColor: textDim,
      signalColor: textDim,
      signalTextColor: text,
      activationBkgColor: mixCss(primary, canvas, 0.3),
      activationBorderColor: primary,
      sequenceNumberColor: text,
      // 注解
      noteBkgColor: mixCss(accent, canvas, 0.18),
      noteTextColor: text,
      noteBorderColor: accent,
      // 类图 / 状态图
      classText: text,
      // 饼图
      pieTitleTextColor: text,
      pieSectionTextColor: dark ? canvas : text,
      pieLegendTextColor: text,
      pieStrokeColor: canvas,
      pieOuterStrokeColor: textFaint,
      pie1: primary,
      pie2: accent,
      pie3: mixCss(primary, canvas, 0.6),
      pie4: mixCss(accent, canvas, 0.6),
      pie5: mixCss(textDim, canvas, 0.5),
      pie6: mixCss(textFaint, canvas, 0.55),
      pie7: mixCss(primary, canvas, 0.35),
      pie8: mixCss(accent, canvas, 0.35),
      // 甘特图
      sectionBkgColor: clusterFill,
      altSectionBkgColor: canvas,
      sectionBkgColor2: mixCss(primary, canvas, 0.1),
      taskBkgColor: nodeFill,
      taskBorderColor: primary,
      taskTextColor: text,
      taskTextDarkColor: text,
      taskTextOutsideColor: text,
      activeTaskBkgColor: mixCss(primary, canvas, 0.55),
      activeTaskBorderColor: primary,
      doneTaskBkgColor: mixCss(textFaint, canvas, 0.4),
      doneTaskBorderColor: textFaint,
      critBkgColor: danger,
      critBorderColor: danger,
      gridColor: textFaint,
    },
  })
}

applyMermaidTheme()

/** 主题切换后重渲染：用 data-raw 里的原始源码重建 <pre class="mermaid">，再按新配色绘制 */
async function rerenderMermaidForTheme() {
  const host = bubbleRef.value ?? contentRef.value
  if (!host) return
  const boxes = Array.from(host.querySelectorAll<HTMLDivElement>('.mermaid-box'))
  for (const box of boxes) {
    const pre = box.querySelector<HTMLElement>('pre.mermaid')
    const raw = pre?.dataset.raw
    const fallbackText = pre?.textContent ?? ''
    const parent = box.parentElement
    if (!parent) continue
    const fresh = document.createElement('pre')
    fresh.className = 'mermaid'
    if (raw) fresh.dataset.raw = raw
    fresh.textContent = decodeMermaidRaw(raw) || fallbackText
    parent.insertBefore(fresh, box)
    box.remove()
    mermaidViews.delete(box)
  }
  applyMermaidTheme()
  await nextTick()
  void renderMermaid()
}

const mdHtml = ref(!props.message.live && isAssistant.value && props.message.content ? md.render(props.message.content) : '')
const mdReady = ref(!props.message.live) // 非 live 历史消息初始即为就绪态，跳过打字机与揭示延迟直接 Markdown
const contentRef = ref<HTMLElement | null>(null)

const shownContent = computed(() => props.message.content.slice(0, textShown.value))

// ---------------- 按轮次分段展示（输出与工具调用交替） ----------------
// 工具卡带 outputBefore（触发时已输出的字符数）时，正文按轮切分并交替呈现：
// 第 N 轮输出文本段 → 第 N 轮工具卡 → 第 N+1 轮输出文本段 … → 最终结果。
// 旧数据（任意卡缺 outputBefore）回退原布局（思考块内工具卡 + 正文整段）。
interface ContentSeg {
  key: string
  text?: string
  card?: ToolCardModel
  /** 文本段在 content 中的起始偏移（打字机揭示按段截取） */
  start: number
}

const segmentedEnabled = computed(() => {
  const cs = props.message.tools
  return cs.length > 0 && cs.every((t) => t.outputBefore != null)
})

const segments = computed<ContentSeg[]>(() => {
  const content = props.message.content
  const cards = props.message.tools
  if (!cards.length) return []
  // 按 outputBefore 升序；并行调用（同偏移）保持 push 顺序（Array.sort 稳定）
  const sorted = [...cards].sort((a, b) => (a.outputBefore ?? 0) - (b.outputBefore ?? 0))
  const segs: ContentSeg[] = []
  let cursor = 0
  sorted.forEach((c, idx) => {
    const ob = c.outputBefore ?? 0
    if (ob > cursor) segs.push({ key: `t${idx}`, text: content.slice(cursor, ob), start: cursor })
    segs.push({ key: `c${idx}`, card: c, start: ob })
    cursor = Math.max(cursor, ob)
  })
  if (cursor < content.length) segs.push({ key: `t${segs.length}`, text: content.slice(cursor), start: cursor })
  return segs
})

// 揭示完成后才逐段渲染 Markdown（响应 mdReady / 段内容变化）
const segHtmlMap = computed<Record<string, string>>(() => {
  const map: Record<string, string> = {}
  if (!mdReady.value) return map
  for (const s of segments.value) {
    if (s.text) map[s.key] = md.render(s.text)
  }
  return map
})

/** 打字机揭示阶段：文本段按其在 content 中的偏移截取已揭示部分 */
function segShownText(s: ContentSeg): string {
  if (!s.text) return ''
  const shown = Math.max(0, Math.min(s.text.length, textShown.value - s.start))
  return s.text.slice(0, shown)
}

// ---------------- 按轮次展示（第 N 轮思考 → 第 N 轮输出 → 第 N 轮工具结果 → 第 N+1 轮思考） ----------------
// 后端按轮结构化持久化（RoundsJson：每轮 { thinking, content, tools[] }），流式事件天然按上述顺序到达
// （round_start 每轮必发，thinking/text/tool 事件依序落入当前轮），这里按轮直读渲染，无需偏移切片/重排。
// 旧数据（无轮结构）回退：分段（输出↔卡交替）或原布局。
interface RoundSeg {
  key: string
  idx: number
  /** 该轮输出文本（服务端按轮持久化，流式实时追加） */
  text: string
  /** 该轮思考文本 */
  thinkText: string
  /** 该轮发起的工具卡（服务端按轮持久化；运行中实时更新结果） */
  cards: ToolCardModel[]
}

const roundLayoutEnabled = computed(() => props.message.rounds.length > 0)

const roundSegs = computed<RoundSeg[]>(() =>
  props.message.rounds.map((r, i) => ({
    key: r.key,
    idx: i,
    text: r.content,
    thinkText: r.thinking,
    cards: r.tools,
  })),
)

/** 轮布局下：每轮思考独立折叠（完成态默认折叠，流式中最新一轮自动展开） */
const roundOpen = ref<boolean[]>([])
watch(
  () => props.message.rounds.length,
  (n) => {
    roundOpen.value = Array.from({ length: n }, (_, i) => (i === n - 1 ? props.message.thinkingOpen : false))
  },
  { immediate: true },
)
watch(
  () => props.message.thinkingOpen,
  (v) => {
    roundOpen.value = roundOpen.value.map((o, i) => (i === roundOpen.value.length - 1 ? v : o))
  },
)
function toggleRound(i: number) {
  roundOpen.value[i] = !roundOpen.value[i]
}

/** contextNotes 中“第 N 轮”类提示在轮布局下由轮标题承担，滤掉避免重复 */
const nonRoundNotes = computed(() =>
  props.message.contextNotes.filter((n) => !/^(第\s*\d+\s*轮|Round\s*\d+)/i.test(n.trim())),
)

// 揭示完成后才逐轮渲染 Markdown（响应 mdReady / 轮内容变化）
const roundHtmlMap = computed<Record<string, string>>(() => {
  const map: Record<string, string> = {}
  if (!mdReady.value) return map
  for (const s of roundSegs.value) {
    if (s.text) map[s.key] = md.render(s.text)
  }
  return map
})

watch(
  () => [shownContent.value, props.message.content] as const,
  async () => {
    if (!isAssistant.value) return
    const full = props.message.content
    const typing = props.message.live && textShown.value < full.length
    if (typing) {
      mdReady.value = false
      return
    }
    if (!segmentedEnabled.value && !roundLayoutEnabled.value) mdHtml.value = md.render(full)
    mdReady.value = true
    await nextTick()
    void renderMermaid()
  },
  { flush: 'post' },
)

onMounted(() => {
  if (isAssistant.value && !props.message.live) {
    if (!segmentedEnabled.value && !roundLayoutEnabled.value) mdHtml.value = md.render(props.message.content)
    mdReady.value = true
    void nextTick(() => {
      // 延迟微小时间确保 v-html 节点完全挂载到 DOM 树
      setTimeout(() => void renderMermaid(), 50)
    })
  }
})

// 主题切换（极光/破晓/午夜/赛博）→ 按新配色重绘本消息里的所有 Mermaid 图
let themeObserver: MutationObserver | undefined
onMounted(() => {
  themeObserver = new MutationObserver((records) => {
    if (records.some((r) => r.attributeName === 'data-theme')) void rerenderMermaidForTheme()
  })
  themeObserver.observe(document.documentElement, { attributes: true, attributeFilter: ['data-theme'] })
})

onUnmounted(() => {
  themeObserver?.disconnect()
  themeObserver = undefined
})

// 监听段落/轮次 HTML 映射更新或就绪状态，确保分段与轮次场景下的 Mermaid 都能被触发渲染
watch(
  () => [mdReady.value, Object.keys(roundHtmlMap.value).length, Object.keys(segHtmlMap.value).length] as const,
  ([ready]) => {
    if (ready) {
      void nextTick(() => {
        setTimeout(() => void renderMermaid(), 50)
      })
    }
  },
  { flush: 'post' },
)

async function renderMermaid() {
  const host = bubbleRef.value ?? contentRef.value
  if (!host) return
  const blocks = Array.from(host.querySelectorAll('pre.mermaid')) as HTMLElement[]
  if (!blocks.length) return
  // 每次绘制前按当前主题刷新配色（切换主题 / 首次挂载都能拿到正确颜色）
  applyMermaidTheme()
  // 必须在 mermaid.run 之前保存原始源码（渲染后 pre 内容会变成 SVG/CSS）
  // 查看源码时把 ICON（emoji 图标）还原为实际字符：移除 🔍🛡️✈️🚦 等图形图标，
  // 保留其余纯文本字符 —— 仅作用于源码视图文本，不影响图上渲染
  const raws = blocks.map((b) => {
    const decoded = decodeMermaidRaw(b.dataset.raw)
    if (decoded) return decoded
    return (b.textContent ?? '').replace(/[\u{1F000}-\u{1FAFF}\u{2600}-\u{27BF}\u{FE0F}]/gu, '')
  })
  try {
    await mermaid.run({ nodes: blocks, suppressErrors: true })
  } catch {
    // 渲染失败保留源码文本，不影响消息
  }
  // 为每个图包一层交互容器 + 工具条（放大/缩小/重置/拖动/源码）
  blocks.forEach((pre, i) => {
    if (pre.parentElement?.classList.contains('mermaid-box')) return
    const wrap = document.createElement('div')
    wrap.className = 'mermaid-box'
    wrap.dataset.idx = String(i)
    pre.parentNode!.insertBefore(wrap, pre)
    wrap.appendChild(pre)
    const view: MermaidView = { scale: 1, panX: 0, panY: 0, dragging: false, showingSource: false, source: raws[i] }
    mermaidViews.set(wrap, view)
    const tools = document.createElement('div')
    tools.className = 'mermaid-tools'
    // 动态创建按钮并绑定事件（避免模板与多图状态错乱）
    const acts: [string, string, string][] = [
      ['out', '缩小', '−'],
      ['in', '放大', '＋'],
      ['reset', '重置（1:1）', '↺'],
      ['drag', '拖动', '✋'],
      ['fullscreen', '全屏放大', '⛶'],
      ['source', '查看源码', '📄'],
      ['copy', '复制源码', '📋'],
    ]
    for (const [act, title, label] of acts) {
      const btn = document.createElement('button')
      btn.dataset.act = act
      btn.title = title
      btn.textContent = label
      tools.appendChild(btn)
    }
    wrap.appendChild(tools)
    applyMermaidView(wrap, view)
  })
}

function applyMermaidView(box: HTMLDivElement, v: MermaidView) {
  const svg = box.querySelector('svg')
  if (svg) {
    svg.style.transform = `translate(${v.panX}px, ${v.panY}px) scale(${v.scale})`
    svg.style.transformOrigin = 'center center'
    svg.style.display = v.showingSource ? 'none' : ''
  }
  // 查看源码时整个 pre.mermaid（图容器）一并隐藏：它也是 .mermaid-box 的 flex 子项，
  // 若只藏 svg，它仍占一半宽度，导致源码框被挤到右侧一半
  const pre = box.querySelector<HTMLElement>('pre.mermaid')
  if (pre) pre.style.display = v.showingSource ? 'none' : ''
  let src = box.querySelector<HTMLElement>('.mermaid-source')
  if (v.showingSource) {
    if (!src) {
      src = document.createElement('pre')
      src.className = 'mermaid-source'
      box.appendChild(src)
    }
    src.textContent = v.source
  } else {
    src?.remove()
  }
  box.classList.toggle('dragging', v.dragging)
}

/** 复制代码块内容（当前 DOM 文本，含已格式化结果） */
async function copyCodeBlock(btn: HTMLButtonElement) {
  const code = btn.closest('.code-wrap')?.querySelector('code')
  const text = code?.textContent ?? ''
  if (text && (await copyText(text))) {
    kernel.notify.success(t('chat.copied'))
  } else if (!text) {
    kernel.notify.warning(t('chat.copyFailed'))
  }
}

/** 按语言格式化代码块（prettier standalone 按需加载）；失败提示不支持 */
async function formatCodeBlock(btn: HTMLButtonElement) {
  const lang = btn.dataset.lang ?? ''
  const wrap = btn.closest('.code-wrap')
  const code = wrap?.querySelector('code')
  if (!code) return
  const label = btn.querySelector('span')
  const origLabel = label?.textContent
  btn.disabled = true
  if (label) label.textContent = '…'
  try {
    const formatted = await formatCode(lang, code.textContent ?? '')
    code.textContent = formatted
    if (code.classList.contains('hljs')) {
      void hljs.highlightElement(code)
    }
    kernel.notify.success(t('chat.formatDone'))
  } catch {
    kernel.notify.error(t('chat.formatFailed'))
  } finally {
    btn.disabled = false
    if (label && origLabel) label.textContent = origLabel
  }
}

/** 消息正文统一点击处理：代码块复制/格式化 → 其余（Mermaid 工具栏等） */
function onContentClick(e: MouseEvent) {
  const btn = (e.target as HTMLElement).closest<HTMLButtonElement>('button[data-act].code-act')
  if (btn) {
    if (btn.dataset.act === 'copy') void copyCodeBlock(btn)
    else if (btn.dataset.act === 'format') void formatCodeBlock(btn)
    return
  }
  onMermaidToolsClick(e)
}

function onMermaidToolsClick(e: MouseEvent) {
  const btn = (e.target as HTMLElement).closest<HTMLElement>('button[data-act]')
  if (!btn) return
  const box = btn.closest<HTMLDivElement>('.mermaid-box')
  if (!box) return
  const v = mermaidViews.get(box)
  if (!v) return
  switch (btn.dataset.act) {
    case 'in':
      v.scale = Math.min(4, v.scale * 1.2)
      break
    case 'out':
      v.scale = Math.max(0.25, v.scale / 1.2)
      break
    case 'reset':
      v.scale = 1
      v.panX = 0
      v.panY = 0
      break
    case 'drag':
      v.dragging = !v.dragging
      break
    case 'source':
      v.showingSource = !v.showingSource
      break
    case 'fullscreen':
      {
        const svg = box.querySelector('svg')
        if (svg) openMermaidViewer(svg.outerHTML)
      }
      break
    case 'copy':
      if (v.source) {
        void copyText(v.source).then((ok) => {
          if (ok) kernel.notify.success(t('chat.copied'))
          else kernel.notify.warning(t('chat.copyFailed'))
        })
      }
      break
  }
  applyMermaidView(box, v)
  e.stopPropagation()
}

function onMermaidPanStart(e: MouseEvent) {
  const box = (e.target as HTMLElement).closest<HTMLDivElement>('.mermaid-box')
  if (!box) return
  const v = mermaidViews.get(box)
  if (!v || !v.dragging) return
  const start = { x: e.clientX, y: e.clientY }
  const move = (ev: MouseEvent) => {
    v.panX += ev.clientX - start.x
    v.panY += ev.clientY - start.y
    start.x = ev.clientX
    start.y = ev.clientY
    applyMermaidView(box, v)
  }
  const up = () => {
    window.removeEventListener('mousemove', move)
    window.removeEventListener('mouseup', up)
  }
  window.addEventListener('mousemove', move)
  window.addEventListener('mouseup', up)
  e.preventDefault()
}

function onMermaidWheel(e: WheelEvent) {
  const box = (e.target as HTMLElement).closest<HTMLDivElement>('.mermaid-box')
  if (!box) return
  const v = mermaidViews.get(box)
  if (!v) return
  const factor = e.deltaY < 0 ? 1.1 : 1 / 1.1
  v.scale = Math.min(4, Math.max(0.25, v.scale * factor))
  applyMermaidView(box, v)
  e.preventDefault()
}

/** 简单 Mermaid 源码格式化：按行拆分、常见分隔符后断行缩进，单行/紧凑源码变为可读多行 */
function formatMermaidSource(raw: string): string {
  if (!raw) return ''
  const lines = raw.split(/\r?\n/)
  // 多行源码原样返回（仅去除多余空行）
  if (lines.length > 1) {
    return lines.filter((l) => l.trim().length > 0).join('\n')
  }
  const single = raw.trim()
  // 单行：在关键分隔符后断行，并用缩进区分层级
  return single
    .replace(/[\n\r]+/g, ' ')
    .replace(/\s*(\{\s*)($)/g, '$1\n')
    .replace(/\s*(\}\s*)/g, '\n$1')
    .replace(/(\s*)(->>|-->|->|==>|-.->|---)|\s+(--)/g, (_m, p1) => (p1 ? `\n  ${p1} ` : '\n  -- '))
    .split('\n')
    .map((l, i) => {
      const depth = (l.match(/^\s{2}/g) ?? []).length
      return '  '.repeat(Math.min(depth, 4)) + l.trim()
    })
    .join('\n')
}

function prettyArgs(raw?: string): string {
  if (!raw) return ''
  try {
    return JSON.stringify(JSON.parse(raw), null, 2)
  } catch {
    return raw
  }
}
</script>

<template>
  <!-- user 话题锚点（话题导航条定位用）：topic- + 消息 id -->
  <div
    class="row"
    :class="message.role"
    :key="message.id"
    :id="message.role === 'user' ? 'topic-' + message.id : undefined"
  >
    <div v-if="isAssistant" class="avatar-mini" aria-hidden="true"><NcIcon name="sparkles" :size="15" :stroke="2" /></div>
    <div class="body">
      <!-- 思考（可折叠）：浅灰背景与最终输出区分；折叠是收起动画，内容始终保留可展开。
           轮布局（roundBoundariesJson 存在）时思考按轮嵌入正文（每轮“思考→工具→输出”），此处整块思考不再渲染；
           否则旧数据（工具卡无轮次信息）保持原布局：思考之后是工具卡，再之后才是正文 -->
      <div
        v-if="isAssistant && !roundLayoutEnabled && !isTeamMessage && (message.reasoning || message.thinkingOpen || message.contextNotes.length > 0 || (message.status === 'sending' && !message.content) || (!segmentedEnabled && message.tools.length > 0))"
        class="think-block"
      >
        <div class="think-head nc-dim" @click="thinkingOpen = !thinkingOpen">
          <NcIcon :class="['caret', { open: thinkingOpen }]" name="chevron-right" :size="14" :stroke="2" />
          <span v-if="showingThinking" class="think-live">
            {{ t('chat.thinkInProgress') }}
            <template v-if="showWait"> · {{ waitSec }}s</template>
          </span>
          <span v-else-if="message.reasoning">{{ t('chat.thinkProcess', { len: message.reasoning.length }) }}</span>
          <span v-else>{{ t('chat.thinkEmpty') }}</span>
        </div>
        <div class="think-body-wrap" :class="{ collapsed: !thinkingOpen && !message.thinkingOpen }">
          <div v-if="message.reasoning" ref="thinkBodyRef" class="think-body">{{ message.reasoning.slice(0, thinkShown) }}</div>
          <div v-else-if="thinkingOpen || message.thinkingOpen" class="think-body nc-dim think-wait">{{ t('chat.thinkingWait') }}</div>
        </div>
        <!-- 旧数据：工具卡保持在思考之后、正文之前 -->
        <template v-if="!segmentedEnabled">
          <ToolCard v-for="tCard in message.tools" :key="tCard.key" :card="tCard" />
        </template>
        <div v-for="(note, i) in message.contextNotes" :key="'n' + i" class="context-note nc-dim">
          <NcIcon name="info" :size="13" /> {{ note }}
        </div>
      </div>

      <!-- 用户附件图片：持久化后走 url（/api/chat/images 鉴权 fetch → blob），内存 pending 走 base64；
           点击进入全屏查看器（滚轮/按钮调 Scale 比例，拖拽移动位置） -->
      <div v-if="!isAssistant && message.images && message.images.length" class="images">
        <img
          v-for="(img, i) in message.images"
          :key="i"
          class="msg-image"
          :src="loadedSrcs[i] || ''"
          :alt="img.fileName || ''"
          @click="openViewer(i)"
        />
      </div>
      <ImageViewer :visible="viewerIndex >= 0" :srcs="previewSrcList" :links="previewLinks" :index="Math.max(0, viewerIndex)" @close="viewerIndex = -1" />

      <!-- Mermaid 全屏查看器（支持滚轮缩放、拖拽平移、1:1复位；点击背景或 ESC 关闭） -->
      <teleport to="body">
        <div
          v-if="mermaidViewerOpen"
          class="mermaid-viewer-mask"
          @wheel.prevent="onMermaidViewerWheel"
          @pointerdown="onMermaidViewerPointerDown"
          @pointermove="onMermaidViewerPointerMove"
          @pointerup="onMermaidViewerPointerUp"
          @pointerleave="onMermaidViewerPointerUp"
          @click="onMermaidViewerClick"
          @dblclick="resetMermaidViewer"
        >
          <div
            class="mermaid-viewer-content"
            :style="{
              transform: `translate(${mermaidViewerTx}px, ${mermaidViewerTy}px) scale(${mermaidViewerScale})`,
              width: mermaidViewerFit.w ? mermaidViewerFit.w + 'px' : undefined,
              height: mermaidViewerFit.h ? mermaidViewerFit.h + 'px' : undefined,
            }"
            v-html="mermaidViewerSvgHtml"
          ></div>
          <div class="iv-toolbar">
            <button type="button" class="iv-btn" :title="t('chat.viewerZoomOut')" @click.stop="zoomMermaidViewer(-1)">−</button>
            <span class="iv-scale">{{ Math.round(mermaidViewerScale * 100) }}%</span>
            <button type="button" class="iv-btn" :title="t('chat.viewerZoomIn')" @click.stop="zoomMermaidViewer(1)">+</button>
            <button type="button" class="iv-btn" :title="t('chat.viewerReset')" @click.stop="resetMermaidViewer">1:1</button>
            <span class="iv-sep"></span>
            <button type="button" class="iv-btn iv-close" :title="t('chat.viewerClose')" @click.stop="closeMermaidViewer">✕</button>
          </div>
        </div>
      </teleport>

      <!-- 团队协作轮次面板（责任方案 → 协助建议 → 评估 → 最终结果；流式中实时增长） -->
      <TeamPanel v-if="isAssistant && isTeamMessage" :rounds="message.teamRounds ?? []" :running="streamingNow" />

      <!-- 正文（打字机揭示 → Markdown + Mermaid；带轮次锚点的新数据按“思考→工具→输出”逐轮展示，
           仅带 outputBefore 的中期数据按“输出段↔工具卡”交替，旧数据整段展示） -->
      <div
        v-if="(isAssistant && (message.content || segmentedEnabled || roundLayoutEnabled || message.status !== 'sending')) || (!isAssistant && message.content)"
        ref="bubbleRef"
        class="bubble"
        :class="{ streaming: streamingNow }"
      >
        <!-- 提问（User 消息）：保留原样输入格式（换行、缩进等），移除代码框样式以防框不全 -->
        <template v-if="!isAssistant">
          <div class="user-text">{{ message.content }}</div>
        </template>
        <template v-else-if="roundLayoutEnabled">
          <div ref="contentRef" class="md-host round-host" @click="onContentClick" @mousedown="onMermaidPanStart" @wheel="onMermaidWheel">
            <div v-if="nonRoundNotes.length" class="context-notes">
              <div v-for="(note, i) in nonRoundNotes" :key="'n' + i" class="context-note nc-dim">
                <NcIcon name="info" :size="13" /> {{ note }}
              </div>
            </div>
            <div v-for="seg in roundSegs" :key="seg.key" class="round">
              <!-- 该轮思考（可折叠标题，默认折叠，点击展开；流式中最新一轮自动展开） -->
              <div v-if="seg.thinkText" class="round-think">
                <div class="think-head nc-dim" @click="toggleRound(seg.idx)">
                  <NcIcon :class="['caret', { open: roundOpen[seg.idx] }]" name="chevron-right" :size="14" :stroke="2" />
                  <span>{{ t('chat.thinkRound', { round: seg.idx + 1, len: seg.thinkText.length }) }}</span>
                </div>
                <div v-if="roundOpen[seg.idx]" class="think-body">{{ seg.thinkText }}</div>
              </div>
              <!-- 该轮输出（模型在该轮先输出文本，响应末尾才发起工具调用）：流式实时纯文本，完成后渲染 Markdown -->
              <div v-if="mdReady && seg.text && roundHtmlMap[seg.key]" class="md md-seg" v-html="roundHtmlMap[seg.key]"></div>
              <div v-else-if="seg.text" class="md md-seg">{{ seg.text }}</div>
              <!-- 该轮发起的工具调用结果（含参数/结果/耗时），紧随该轮输出显示 -->
              <ToolCard v-for="card in seg.cards" :key="card.key" :card="card" />
            </div>
            <span v-if="!message.content && streamingNow" class="skeleton">▍</span>
            <span v-else-if="!message.content && message.status === 'stopped'" class="nc-dim">{{ t('chat.stoppedNote') }}</span>
            <span v-else-if="!message.content && message.status === 'failed'" class="nc-dim">{{ t('chat.failedNote') }}</span>
          </div>
        </template>
        <template v-else-if="segmentedEnabled">
          <div ref="contentRef" class="md-host" @click="onContentClick" @mousedown="onMermaidPanStart" @wheel="onMermaidWheel">
            <template v-for="seg in segments" :key="seg.key">
              <ToolCard v-if="seg.card" :card="seg.card" />
              <div v-else-if="seg.text && (mdReady ? segHtmlMap[seg.key] : segShownText(seg))" class="md md-seg" v-html="mdReady ? segHtmlMap[seg.key] : segShownText(seg)"></div>
            </template>
            <span v-if="!message.content && streamingNow" class="skeleton">▍</span>
            <span v-else-if="!message.content && message.status === 'stopped'" class="nc-dim">{{ t('chat.stoppedNote') }}</span>
            <span v-else-if="!message.content && message.status === 'failed'" class="nc-dim">{{ t('chat.failedNote') }}</span>
          </div>
        </template>
        <template v-else>
          <template v-if="message.content && !mdReady"><div class="plain-text">{{ shownContent }}</div></template>
          <div v-else-if="mdReady" ref="contentRef" class="md" v-html="mdHtml" @click="onContentClick" @mousedown="onMermaidPanStart" @wheel="onMermaidWheel"></div>
          <span v-else-if="streamingNow" class="skeleton">▍</span>
          <span v-else-if="message.status === 'stopped'" class="nc-dim">{{ t('chat.stoppedNote') }}</span>
          <span v-else-if="message.status === 'failed'" class="nc-dim">{{ t('chat.failedNote') }}</span>
        </template>
      </div>

      <!-- 用量/模型信息 -->
      <div v-if="isAssistant && message.usage" class="usage nc-dim">
        <template v-if="message.usage.ocrMs > 0">{{ t('chat.usageOcr', { ms: message.usage.ocrMs }) }}</template>
        {{ t('chat.usageTokens', { model: message.model ?? '', tokens: message.usage.totalTokens }) }}
        <template v-if="message.usage.ttftMs > 0">{{ t('chat.usageTtft', { ms: message.usage.ttftMs }) }}</template>
        <template v-if="message.usage.totalMs > 0">{{ t('chat.usageTotalMs', { ms: message.usage.totalMs }) }}</template>
      </div>

      <!-- 话题操作：收藏 / 复制 / 重新生成 / 删除（消息就绪后显示；收藏=提问+回答一起；提问框无 重新生成） -->
      <div v-if="actionReady" class="actions">
        <button class="act" :title="t('chat.favorite')" :aria-label="t('chat.favorite')" @click="emit('favorite', message)"><NcIcon name="star" :size="15" /></button>
        <button class="act" :title="t('chat.copy')" :aria-label="t('chat.copy')" @click="copyContent"><NcIcon name="copy" :size="15" /></button>
        <el-tooltip v-if="isAssistant && message.usage && usageStats" placement="top" :show-after="150" transition="false" popper-class="token-pop">
          <template #content>
            <div class="tp-title">{{ t('chat.tokenTitle') }}</div>
            <div v-for="r in usageStats" :key="r.label" class="tp-row">
              <span class="tp-label">{{ r.label }}</span><b class="tp-val">{{ r.value }}</b>
            </div>
          </template>
          <button class="act act-token" :title="t('chat.tokenTitle')"><NcIcon name="zap" :size="14" /><span>{{ t('chat.tokenAction') }}</span></button>
        </el-tooltip>
        <button v-if="isAssistant" class="act" :title="t('chat.download')" :aria-label="t('chat.download')" :disabled="downloading" @click="downloadImage"><NcIcon :class="{ spin: downloading }" :name="downloading ? 'loader' : 'download'" :size="15" /></button>
        <button v-if="isAssistant" class="act" :title="t('chat.regenerate')" :aria-label="t('chat.regenerate')" @click="emit('regenerate', message.id)"><NcIcon name="refresh" :size="15" /></button>
        <button class="act danger" :title="t('common.delete')" :aria-label="t('common.delete')" @click="emit('remove', message)"><NcIcon name="trash" :size="15" /></button>
      </div>
    </div>
    <div v-if="!isAssistant && statusText[message.status]" class="status nc-dim">
      {{ statusText[message.status] }}
    </div>
  </div>
</template>

<style scoped>
.row {
  /* 消息行宽度 = 剩余聊天区宽度的 80%（MessageList 注入 --nc-msg-w），随窗口动态缩放；
     另设阅读舒适上限（约 860px），超宽屏不再无限拉长行长 */
  width: var(--nc-msg-w, 80%);
  max-width: var(--nc-msg-max, 860px);
  margin-left: auto;
  margin-right: auto;
  display: flex;
  gap: 12px;
  margin-bottom: 18px;
  align-items: flex-start;
}

.row.user {
  flex-direction: row-reverse;
}

.avatar-mini {
  width: 28px;
  height: 28px;
  border-radius: 9px;
  flex-shrink: 0;
  background: linear-gradient(135deg, var(--nc-primary), color-mix(in srgb, var(--nc-primary) 55%, #6366f1));
  color: var(--nc-primary-contrast);
  display: flex;
  align-items: center;
  justify-content: center;
  margin-top: 2px;
}

/* 回答行的头像不占布局宽度：回答框（思考框）宽度 = 行宽 = 容器宽 */
.row.assistant {
  position: relative;
}

.row.assistant .avatar-mini {
  position: absolute;
  right: 100%;
  margin-right: 12px;
}

/* 消息列过窄时（左侧留白放不下外置头像）隐藏回答头像，避免被侧栏边缘裁切 */
@container msglist (max-width: 560px) {
  .row.assistant .avatar-mini {
    display: none;
  }
}

.body {
  width: 100%;
  min-width: 120px;
  line-height: 1.6;
}

/* 提问：宽度自适应内容（短问题小气泡、右对齐），最长不超过回答宽度的 ~75% */
.row.user .body {
  width: auto;
  max-width: 75%;
  min-width: 0;
  display: flex;
  flex-direction: column;
  align-items: flex-end;
}

/* 角色区分（ChatGPT / Claude 式）：提问 = 柔和实底气泡；回答 = 无框正文直接铺在画布上 */
.row.user .bubble {
  background: var(--nc-user-bubble);
  border-color: transparent;
  border-radius: 18px 18px 6px 18px;
  padding: 9px 15px;
}

.row.assistant .bubble {
  background: transparent;
  border-color: transparent;
  padding: 2px 0;
  border-radius: 0;
}

.bubble.streaming {
  border-color: transparent;
}

.images {
  display: flex;
  flex-wrap: wrap;
  gap: 8px;
  margin-bottom: 6px;
  justify-content: flex-end;
}

.msg-image {
  max-width: 220px;
  max-height: 220px;
  border-radius: 12px;
  border: 1px solid var(--nc-border);
  object-fit: cover;
  cursor: zoom-in;
}

.status {
  font-size: 12px;
  margin-top: 4px;
}
/* ---- 思考区：轻量可折叠（细边 + 极淡底），折叠为收起动画，内容始终在 DOM ---- */
.think-block {
  margin-bottom: 10px;
  border: 1px solid var(--nc-border);
  border-radius: 12px;
  padding: 6px 12px;
  background: var(--nc-surface-2);
}

.think-head {
  font-size: 12.5px;
  cursor: pointer;
  user-select: none;
  display: flex;
  gap: 6px;
  align-items: center;
  color: var(--nc-text-dim);
  padding: 2px 0;
  transition: color 0.15s;
}

.think-head:hover {
  color: var(--nc-text);
}

/* 思考进行中：文字微光扫过（替代 emoji） */
.think-live {
  background: linear-gradient(90deg, var(--nc-text-dim) 0%, var(--nc-text) 50%, var(--nc-text-dim) 100%);
  background-size: 200% 100%;
  -webkit-background-clip: text;
  background-clip: text;
  color: transparent;
  animation: nc-shimmer 1.8s linear infinite;
}

@keyframes nc-shimmer {
  to {
    background-position: -200% 0;
  }
}

.caret {
  transition: transform 0.18s;
  display: inline-block;
  opacity: 0.8;
}

.caret.open {
  transform: rotate(90deg);
}

.think-body-wrap {
  max-height: 420px;
  overflow: hidden;
  transition: max-height 0.25s ease;
}

.think-body-wrap.collapsed {
  max-height: 0;
}

.think-body {
  margin: 6px 0 4px;
  font-size: 13px;
  line-height: 1.6;
  white-space: pre-wrap;
  color: var(--nc-text-dim);
  max-height: 320px;
  overflow-y: auto;
  padding: 2px 0 2px 12px;
  border-left: 2px solid var(--nc-border-strong);
}

.context-note {
  display: flex;
  align-items: center;
  gap: 5px;
  font-size: 12px;
  margin-top: 4px;
}

/* ---- 轮次布局（思考 → 工具 → 输出）---- */
.round-host .context-notes {
  margin-bottom: 6px;
}

.round {
  display: flex;
  flex-direction: column;
  gap: 6px;
  margin-bottom: 10px;
}

.round-think {
  border: 1px solid var(--nc-border);
  border-radius: 12px;
  padding: 4px 12px;
  background: var(--nc-surface-2);
}

.round-think .think-head {
  padding: 2px 0;
}

.round-host .md-seg {
  margin: 0;
}

.skeleton {
  display: inline-block;
  width: 8px;
  height: 8px;
  border-radius: 50%;
  vertical-align: middle;
  background: var(--nc-text);
  color: transparent;
  overflow: hidden;
  animation: nc-pulse 1s ease-in-out infinite;
}

@keyframes nc-pulse {
  50% {
    transform: scale(0.6);
    opacity: 0.4;
  }
}

.usage {
  font-size: 11.5px;
  margin-top: 6px;
  color: var(--nc-text-faint);
}

/* ---- 话题操作按钮（图标化 + tooltip；hover 显示，最新回答常驻） ---- */
.actions {
  margin-top: 4px;
  margin-left: -6px;
  opacity: 0;
  transition: opacity 0.15s;
  display: flex;
  align-items: center;
  gap: 0;
}

.row.user .actions {
  margin-left: 0;
  margin-right: -6px;
}

.body:hover .actions,
.row:focus-within .actions {
  opacity: 1;
}

.act {
  display: inline-flex;
  align-items: center;
  justify-content: center;
  gap: 4px;
  min-width: 28px;
  height: 28px;
  border: none;
  background: transparent;
  cursor: pointer;
  padding: 0 6px;
  font-size: 12px;
  border-radius: 7px;
  color: var(--nc-text-faint);
  transition: background 0.15s, color 0.15s;
}

.act:hover {
  background: var(--nc-surface-2);
  color: var(--nc-text);
}

.act:focus-visible {
  outline: 2px solid color-mix(in srgb, var(--nc-primary) 70%, transparent);
}

.act.danger:hover {
  color: var(--nc-danger);
}

.spin {
  animation: nc-spin 0.9s linear infinite;
}

@keyframes nc-spin {
  to {
    transform: rotate(360deg);
  }
}
/* ---- 打字机阶段的纯文本 ---- */
.plain-text {
  white-space: pre-wrap;
}

/* ---- 提问（User 消息）文本：保留原样输入格式（换行、缩进），无代码框装饰 ---- */
.user-text {
  font-size: 14px;
  line-height: 1.65;
  white-space: pre-wrap;
  word-break: break-word;
  color: var(--nc-text);
}
</style>

<!--
  全局（非 scoped）Markdown 内容样式：
  v-html 渲染的内容不在组件 scoped 作用域内，scoped + :deep() 的覆盖不可靠，
  这里统一用全局类 .md 直接控制，行距压到 1.3（密集排版）。
-->
<style>
/* 行距唯一事实源 = .md 容器（继承给所有子元素），子元素不再单独设 line-height；
   在原 1.5 基础上加大 30% 到 1.95，提升长段落与列表文本的呼吸感与可读性；
   white-space 必须设为 normal，重置继承自外层 .bubble 的 pre-wrap，
   避免 Markdown 渲染生成的 HTML 块级标签之间的空白换行符（如 </p>\n<p>、</li>\n<li>）被渲染成额外的空行，导致行距异常过大。 */
.md {
  white-space: normal;
  line-height: 1.95 !important;
  font-size: 14px;
  color: var(--nc-text);
}

.md > :first-child {
  margin-top: 0 !important;
}

.md > :last-child {
  margin-bottom: 0 !important;
}

.md p {
  margin: 0.45em 0 !important;
}

.md li {
  margin: 0.15em 0 !important;
}

.md li::marker {
  color: var(--nc-text-faint);
}

.md ol,
.md ul {
  margin: 0.4em 0 !important;
  padding-left: 1.4em;
}

.md h1,
.md h2,
.md h3,
.md h4 {
  margin: 0.9em 0 0.35em !important;
  font-weight: 650;
  letter-spacing: -0.01em;
  line-height: 1.3;
}

.md h1 { font-size: 1.4em; }
.md h2 { font-size: 1.24em; }
.md h3 { font-size: 1.1em; }
.md h4 { font-size: 1em; }

.md strong {
  font-weight: 650;
}

.md a {
  color: var(--nc-primary);
  text-decoration: underline;
  text-decoration-color: color-mix(in srgb, var(--nc-primary) 40%, transparent);
  text-underline-offset: 2px;
}

.md a:hover {
  text-decoration-color: var(--nc-primary);
}

.md hr {
  border: none;
  border-top: 1px solid var(--nc-border);
  margin: 1em 0 !important;
}

.md img {
  max-width: 100%;
  border-radius: 10px;
}

.md blockquote {
  border-left: 3px solid var(--nc-border-strong);
  margin: 0.5em 0 !important;
  padding: 0 0 0 12px;
  color: var(--nc-text-dim);
}

/* 表格：圆角外框 + 表头底色 + 斑马行 */
.md table {
  border-collapse: separate;
  border-spacing: 0;
  margin: 0.6em 0 !important;
  border: 1px solid var(--nc-border);
  border-radius: 10px;
  overflow: hidden;
  font-size: 13px;
}

.md th,
.md td {
  border: none;
  border-bottom: 1px solid var(--nc-border);
  padding: 6px 12px;
  text-align: left;
}

.md th + th,
.md td + td {
  border-left: 1px solid var(--nc-border);
}

.md tr:last-child td {
  border-bottom: none;
}

.md th {
  background: var(--nc-surface-2);
  font-weight: 600;
}

.md tbody tr:nth-child(even) td {
  background: color-mix(in srgb, var(--nc-surface-2) 50%, transparent);
}

.md code {
  font-family: var(--nc-font-mono);
  font-size: 0.88em;
}

.md :not(pre) > code {
  background: var(--nc-surface-3);
  padding: 0.12em 0.4em;
  border-radius: 5px;
}

.md pre {
  background: var(--nc-code-bg, var(--nc-surface-2));
  border: 1px solid var(--nc-border);
  border-radius: 12px;
  padding: 12px 14px;
  overflow-x: auto;
  margin: 0.6em 0 !important;
}
/* Mermaid 图：居中、自适应宽度 + 交互工具条（放大/缩小/重置/拖动/全屏） */
.md pre.mermaid {
  background: transparent;
  border: none;
  text-align: center;
  padding: 4px 0;
  overflow: visible;
}

.md pre.mermaid svg {
  max-width: 100%;
  height: auto;
  margin: 0 auto;
  transition: transform 0.1s ease-out;
}

.mermaid-box {
  position: relative;
  margin: 8px 0;
  overflow: hidden;
  border: 1px solid var(--nc-border);
  border-radius: 10px;
  /* 图必须有确定画布色：与 mermaid 配色里的 background 保持一致，
     避免深色主题下半透明卡片 + 透明 SVG 让连线“浮”在暗背景上看不清 */
  background: var(--nc-surface-solid, var(--nc-surface));
  min-height: 120px;
  display: flex;
  align-items: center;
  justify-content: center;
  padding: 10px 12px;
  box-sizing: border-box;
}

.mermaid-box pre.mermaid {
  margin: 0 !important;
  width: 100%;
  height: 100%;
  display: flex;
  align-items: center;
  justify-content: center;
}

.mermaid-box .mermaid-tools {
  position: absolute;
  top: 6px;
  right: 6px;
  display: flex;
  gap: 3px;
  background: var(--nc-surface);
  border: 1px solid var(--nc-border);
  border-radius: 8px;
  padding: 3px;
  opacity: 0.6;
  transition: opacity 0.15s;
  z-index: 5;
  user-select: none;
  box-shadow: 0 2px 8px rgba(0, 0, 0, 0.1);
}

.mermaid-box:hover .mermaid-tools {
  opacity: 1;
}

.mermaid-box .mermaid-tools button {
  min-width: 24px;
  height: 24px;
  border: none;
  background: transparent;
  color: var(--nc-text);
  border-radius: 5px;
  cursor: pointer;
  font-size: 13px;
  line-height: 1;
  display: inline-flex;
  align-items: center;
  justify-content: center;
}

.mermaid-box .mermaid-tools button:hover {
  background: rgba(148, 163, 184, 0.2);
}

.mermaid-box.dragging {
  cursor: grab;
}

.mermaid-box.dragging:active {
  cursor: grabbing;
}

.mermaid-source {
  font-family: var(--nc-font-mono, ui-monospace, SFMono-Regular, Menlo, monospace);
  font-size: 12px;
  line-height: 1.5;
  color: var(--nc-text);
  background: rgba(0, 0, 0, 0.25);
  border-radius: 8px;
  padding: 10px 12px;
  margin: 0;
  /* 作为 .mermaid-box（flex 容器）内唯一的可见子项：弹性占满整行宽 */
  flex: 1 1 100%;
  min-width: 0;
  max-width: 100%;
  width: auto;
  box-sizing: border-box;
  overflow-x: auto;
  white-space: pre;
  text-align: left;
  align-self: stretch;
}

/* 全屏查看器（teleport 到 body）：定位/层级/背景必须在本组件内自带，
   不能依赖 ImageViewer.vue 的 scoped .iv-mask —— scoped 选择器带的是该组件的
   data-v 哈希，与本组件 teleport 出的节点不匹配，否则浮层会落到页面末尾且透明不可见 */
.mermaid-viewer-mask {
  position: fixed;
  inset: 0;
  z-index: 3000;
  display: flex;
  align-items: center;
  justify-content: center;
  background: rgba(10, 16, 30, 0.92);
  cursor: grab;
  user-select: none;
  overflow: hidden;
  touch-action: none;
}

.mermaid-viewer-mask:active {
  cursor: grabbing;
}

.mermaid-viewer-content {
  max-width: 95vw;
  max-height: 90vh;
  display: flex;
  align-items: center;
  justify-content: center;
  pointer-events: none;
  transition: transform 0.1s ease-out;
}

.mermaid-viewer-content :deep(svg) {
  /* 尺寸由容器（按视口等比适配）决定，SVG 铺满容器并按 preserveAspectRatio 自动等比留白，
     避免 mermaid 原始 width/height 很小时全屏里依旧是巴掌大的图 */
  width: 100% !important;
  height: 100% !important;
  max-width: none !important;
  max-height: none !important;
  display: block;
  /* 与行内画布同色，保证全屏里连线/文字对比度一致 */
  background: var(--nc-surface-solid, var(--nc-surface));
  border-radius: 8px;
  padding: 16px;
  box-sizing: border-box;
  box-shadow: 0 10px 40px rgba(0, 0, 0, 0.5);
}

/* 查看器工具条（同样自带样式，不依赖 ImageViewer 的 scoped .iv-* 规则） */
.mermaid-viewer-mask .iv-toolbar {
  position: absolute;
  bottom: 22px;
  left: 50%;
  transform: translateX(-50%);
  display: flex;
  align-items: center;
  gap: 10px;
  padding: 6px 12px;
  background: rgba(30, 41, 59, 0.85);
  border: 1px solid rgba(148, 163, 184, 0.35);
  border-radius: 10px;
  backdrop-filter: blur(4px);
}

.mermaid-viewer-mask .iv-btn {
  min-width: 30px;
  height: 30px;
  padding: 0;
  border: none;
  border-radius: 6px;
  background: rgba(148, 163, 184, 0.18);
  color: #e2e8f0;
  font-size: 15px;
  line-height: 1;
  cursor: pointer;
}

.mermaid-viewer-mask .iv-btn:hover {
  background: rgba(148, 163, 184, 0.35);
}

.mermaid-viewer-mask .iv-close {
  margin-left: 6px;
  background: rgba(239, 68, 68, 0.55);
}

.mermaid-viewer-mask .iv-close:hover {
  background: rgba(239, 68, 68, 0.8);
}

.mermaid-viewer-mask .iv-sep {
  width: 1px;
  height: 18px;
  margin: 0 2px;
  background: rgba(148, 163, 184, 0.35);
}

.mermaid-viewer-mask .iv-scale {
  min-width: 52px;
  text-align: center;
  color: #e2e8f0;
  font-size: 13px;
  font-variant-numeric: tabular-nums;
}

/* ---- Token 使用情况浮窗（popper teleport 到 body，需非 scoped 样式） ---- */
.token-pop {
  max-width: 260px;
}

.token-pop .tp-title {
  font-size: 12px;
  font-weight: 600;
  margin-bottom: 6px;
  color: inherit;
}

.token-pop .tp-row {
  display: flex;
  justify-content: space-between;
  align-items: baseline;
  gap: 18px;
  font-size: 12px;
  line-height: 1.7;
}

.token-pop .tp-label {
  color: var(--nc-dim, #94a3b8);
  white-space: nowrap;
}

.token-pop .tp-val {
  font-weight: 600;
  white-space: nowrap;
}
</style>
