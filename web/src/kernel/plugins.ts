import { reactive, watch } from 'vue'
import { Service, Context } from 'cordis'
import { ElMessage } from 'element-plus'
import { http, streamGet, streamPost, tokenStore, translateError } from '@/api/http'
import { i18n } from '@/i18n'
import type {
  AgentEventDto,
  AuthProviderDto,
  ChatMessageDto,
  ChatSessionDto,
  ChatSettings,
  LoginResponse,
  UserProfile,
  WorkspaceDto,
} from '@/api/types'
import { uuid } from '@/utils/uuid'

export type ApprovalDecision = 'Approved' | 'Rejected'

// ---------------------------------------------------------------- 工具

function uid(): string {
  return uuid()
}

const nowIso = () => new Date().toISOString()

// ---------------------------------------------------------------- 消息模型

export type UiMessageStatus = 'sending' | 'complete' | 'stopped' | 'failed'

export interface ToolCard {
  key: string
  serverName?: string
  toolName: string
  argumentsJson?: string
  approvalId?: string
  approvalStatus?: 'pending' | 'approved' | 'rejected' | 'expired'
  status: 'running' | 'ok' | 'error'
  resultPreview?: string
  errorCode?: string
  durationMs?: number
  /** 工具调用唯一 id（服务端下发，start/result 精确配对，支持同名工具并行） */
  callId?: number
  /**
   * 工具调用发生时已输出的 assistant 文本字符数 = 轮次边界（后端 toolTrace.outputBefore）。
   * 前端据此把正文与工具卡按轮次交替展示：第 N 轮输出 → 第 N 轮工具调用 → 第 N+1 轮输出…
   */
  outputBefore?: number
}

export interface RoundSeg {
  key: string
  /** 该轮思考全文 */
  thinking: string
  /** 该轮输出全文 */
  content: string
  /** 该轮发起的工具调用结果（服务端按轮持久化；引用与 message.tools 同卡共享，结果回填同步可见） */
  tools: ToolCard[]
}

/**
 * 团队协作轮段（服务端 RoundsJson 团队形态：[{round, phase, engineerId, engineer, text, thinking, tools}]）：
 * phase: solution=责任方案 / suggestion=协助建议 / eval=责任评估 / final=最终结果
 */
export interface TeamRoundSeg {
  round: number
  phase: string
  engineerId?: string
  engineer?: string
  text: string
  /** 该工程师的推理过程（流式中 team_think_delta 持续累积；思考先于正文） */
  thinking?: string
  /** 该工程师本段调用的工具卡（流式中 team_tool_start/team_tool_result 更新；与普通聊天 ToolCard 同结构） */
  tools: ToolCard[]
}

/** 团队工程师（会话级配置） */
export interface TeamEngineerDto {
  id?: string | null
  name: string
  role: number // 1=Responsible, 2=Assistant
  providerId: string
  modelId: string
  displayOrder: number
  enabled: boolean
}

export interface TeamConfigDto {
  enabled: boolean
  maxRounds: number
  parallel: boolean
  stopOnConsensus: boolean
  maxParallel: number
  engineers: TeamEngineerDto[]
}

export type TeamConfigUpsert = Omit<TeamConfigDto, 'engineers'> & { engineers: TeamEngineerDto[] }

export interface UiMessage {
  id: string
  role: 'user' | 'assistant' | 'system'
  content: string
  reasoning: string
  thinkingOpen: boolean
  tools: ToolCard[]
  contextNotes: string[]
  /** 按轮结构（后端 roundsJson；流式中由 round_start 开始、think/text/tool 事件依次累积入当前轮）——
   *  存在时按“第 N 轮思考 → 第 N 轮输出 → 第 N 轮工具结果 → 第 N+1 轮思考…”天然顺序展示；
   *  旧数据（无轮结构）回退原布局（思考块 + 工具卡 + 正文交替） */
  rounds: RoundSeg[]
  /** 团队协作轮段（团队模式消息；与 rounds 互斥：roundsJson 只要含 phase 即归此结构） */
  teamRounds: TeamRoundSeg[]
  status: UiMessageStatus
  /** 实时流消息（本轮 send 产生）：前端以打字机呈现；历史/重放消息为 false，直接全量显示 */
  live: boolean
  /** 图片附件：流式中/内存消息带 base64 直显；服务端重拉（刷新/切会话）后带 url 经 /api/chat/images 回读 */
  images?: { fileName?: string; mimeType?: string; base64?: string; url?: string }[]
  model?: string
  usage?: {
    promptTokens: number
    completionTokens: number
    reasoningTokens: number
    cacheTokens: number
    totalTokens: number
    rounds: number
    tools: number
    cost: number
    ttftMs: number
    totalMs: number
    ocrMs: number
    subAgentCount: number
    subAgentInputTokens: number
    subAgentOutputTokens: number
    plannerInputTokens: number
    plannerOutputTokens: number
  }
  createdAt: number
  clientMessageId?: string
}

const emptyAssistant = (): UiMessage => ({
  id: uid(),
  role: 'assistant',
  content: '',
  reasoning: '',
  thinkingOpen: false,
  tools: [],
  contextNotes: [],
  rounds: [],
  teamRounds: [],
  status: 'sending',
  live: true,
  createdAt: Date.now(),
})

// ---------------------------------------------------------------- 通知

export class NotifyService extends Service {
  constructor(ctx: Context) {
    super(ctx, 'notify')
  }

  error(message: string, code?: string) {
    ElMessage.error(code ? `${message}（${code}）` : message)
  }

   info(message: string) {
    ElMessage.info(message)
  }

  warning(message: string) {
    ElMessage.warning(message)
  }

  success(message: string) {
    ElMessage.success(message)
  }
}

// ---------------------------------------------------------------- 主题（换肤）

export type ThemeName = 'aurora' | 'dawn' | 'midnight' | 'cyber'

const THEMES: readonly ThemeName[] = ['aurora', 'dawn', 'midnight', 'cyber']

/** 默认主题：未主动选择过主题的用户使用 */
export const DEFAULT_THEME: ThemeName = 'cyber'

/** 解析服务端持久化的上下文提示（JSON 字符串数组）；损坏/空值一律返回空数组 */
function parseContextNotes(raw?: string): string[] {
  if (!raw) return []
  try {
    const parsed = JSON.parse(raw)
    if (!Array.isArray(parsed)) return []
    return parsed.map((x) => String(x ?? '').trim()).filter((x) => x.length > 0)
  } catch {
    return []
  }
}
const THEME_KEY = 'nextchats.theme'
/** 标记“用户主动选择过主题”（旧版启动时会把默认值 aurora 自动写入 THEME_KEY，需借此区分） */
const THEME_EXPLICIT_KEY = 'nextchats.theme.explicit'

export class ThemeService extends Service {
  state = reactive({ theme: DEFAULT_THEME as ThemeName })

  constructor(ctx: Context) {
    super(ctx, 'theme')
    const saved = localStorage.getItem(THEME_KEY) as ThemeName | null
    const explicit = localStorage.getItem(THEME_EXPLICIT_KEY) === '1'
    // 一次性迁移：旧版无论是否手选都会落盘 'aurora'（当时的默认值），无显式标记时视为“未选择”，
    // 让其跟随新默认；破晓 / 午夜 / 赛博只可能是手动选择，予以保留
    if (saved && THEMES.includes(saved) && (explicit || saved !== 'aurora')) {
      this.state.theme = saved
    } else if (saved) {
      localStorage.removeItem(THEME_KEY)
    }
    this.apply()
  }

  apply() {
    document.documentElement.dataset.theme = this.state.theme
    document.documentElement.classList.toggle('dark', this.state.theme === 'midnight' || this.state.theme === 'cyber')
    this.ctx.emit('theme:changed', this.state.theme)
  }

  /** 用户主动换肤：持久化并打上显式标记（此后不再跟随默认主题变化） */
  set(theme: ThemeName) {
    this.state.theme = theme
    localStorage.setItem(THEME_KEY, theme)
    localStorage.setItem(THEME_EXPLICIT_KEY, '1')
    this.apply()
  }
}

// ---------------------------------------------------------------- 个人偏好（localStorage + 服务端同步）

export class SettingsService extends Service {
  state = reactive<{
    chat: ChatSettings
    threeEnabled: boolean
    loaded: boolean
  }>({
    chat: { providerId: null, modelId: null, promptId: null, mcpServerIds: [], skillIds: [], delegationEnabled: false, subAgentModelId: null, llmFailoverEnabled: true, toolTrimEnabled: false },
    threeEnabled: true,
    loaded: false,
  })

  private static readonly LOCAL_KEY = 'nextchats.prefs'

  constructor(ctx: Context) {
    super(ctx, 'settings')
    this.loadLocal()
  }

  private loadLocal() {
    try {
      const raw = localStorage.getItem(SettingsService.LOCAL_KEY)
      if (raw) {
        const parsed = JSON.parse(raw) as { chat?: ChatSettings; threeEnabled?: boolean }
        if (parsed.chat) this.state.chat = { ...this.state.chat, ...parsed.chat }
        if (typeof parsed.threeEnabled === 'boolean') this.state.threeEnabled = parsed.threeEnabled
      }
    } catch {
      /* 忽略损坏的本地缓存 */
    }
  }

  private persistLocal() {
    localStorage.setItem(
      SettingsService.LOCAL_KEY,
      JSON.stringify({ chat: this.state.chat, threeEnabled: this.state.threeEnabled }),
    )
  }

  updateChat(patch: Partial<ChatSettings>) {
    this.state.chat = { ...this.state.chat, ...patch }
    this.persistLocal()
    this.ctx.emit('chat:settings-changed', this.state.chat)
    void this.syncToServer()
  }

  toggleThree(enabled?: boolean) {
    this.state.threeEnabled = enabled ?? !this.state.threeEnabled
    this.persistLocal()
    this.ctx.emit('three:toggled', this.state.threeEnabled)
  }

  /** 推送到服务端（下次自动记住）；失败延迟重试一次，防止记忆丢失 */
  async syncToServer() {
    const put = () =>
      http.put('/api/me/settings', {
        'chat.providerId': this.state.chat.providerId ?? '',
        'chat.modelId': this.state.chat.modelId ?? '',
        'chat.promptId': this.state.chat.promptId ?? '',
        'chat.mcpServers': JSON.stringify(this.state.chat.mcpServerIds),
        'chat.skills': JSON.stringify(this.state.chat.skillIds),
        'agent.delegationEnabled': this.state.chat.delegationEnabled ? 'true' : 'false',
        'chat.subAgentModelId': this.state.chat.subAgentModelId ?? '',
        'agent.llmFailoverEnabled': this.state.chat.llmFailoverEnabled === false ? 'false' : 'true',
        'agent.toolTrimEnabled': this.state.chat.toolTrimEnabled ? 'true' : 'false',
      })
    try {
      await put()
    } catch {
      await new Promise((r) => setTimeout(r, 5000))
      try {
        await put()
      } catch {
        /* 仍失败则放弃，本地已持久化，下次打开会再次尝试 */
      }
    }
  }

  /** 登录后拉取服务端记忆（服务端优先） */
  async pullFromServer() {
    try {
      const remote = (await http.get<Record<string, string>>('/api/me/settings')) ?? {}
      const providerId = remote['chat.providerId'] || null
      const modelId = remote['chat.modelId'] || null
      const promptId = remote['chat.promptId'] || null
      const delegationEnabled = remote['agent.delegationEnabled'] === 'true'
      const subAgentModelId = remote['chat.subAgentModelId'] || null
      // LLM 容错性默认开启：仅服务端显式保存 "false" 时关闭
      const llmFailoverEnabled = remote['agent.llmFailoverEnabled'] !== 'false'
      // 工具集按需裁剪默认关闭：仅服务端显式保存 "true" 时开启
      const toolTrimEnabled = remote['agent.toolTrimEnabled'] === 'true'
      let mcpServerIds: string[] = []
      let skillIds: string[] = []
      try {
        mcpServerIds = JSON.parse(remote['chat.mcpServers'] ?? '[]')
        skillIds = JSON.parse(remote['chat.skills'] ?? '[]')
      } catch {
        /* 忽略 */
      }
      this.state.chat = { providerId, modelId, promptId, mcpServerIds, skillIds, delegationEnabled, subAgentModelId, llmFailoverEnabled, toolTrimEnabled }
      this.persistLocal()
      this.state.loaded = true
    } catch {
      this.state.loaded = true
    }
  }
}

// ---------------------------------------------------------------- 认证

export class AuthService extends Service {
  state = reactive({ user: null as UserProfile | null, ready: false })

  constructor(ctx: Context) {
    super(ctx, 'auth')
  }

  async login(username: string, password: string, authType?: string) {
    const res = await http.post<LoginResponse>('/api/auth/login', {
      username,
      password,
      authType: authType || 'default',
    })
    tokenStore.set(res.token)
    tokenStore.setRefresh(res.refreshToken)
    this.state.user = res.user
    this.state.ready = true
    this.ctx.emit('auth:changed', res.user)
  }

  /** 登录页可选的鉴权方式（default 恒存在；其余为已启用的内部鉴权，如 acs / ucs） */
  async fetchAuthProviders() {
    return http.get<AuthProviderDto[]>('/api/auth/providers')
  }

  /** 登录失效（401 且刷新失败）时清空会话状态：避免守卫误判“已登录”导致跳转死锁 */
  invalidate() {
    tokenStore.clearAll()
    this.state.user = null
    this.state.ready = true
  }

  async logout() {
    // 通知服务端撤销本会话刷新令牌（尽力而为：access 已过期时 401 也不阻塞本地登出）
    const rt = tokenStore.getRefresh()
    if (rt) {
      try {
        await http.post('/api/auth/logout', { refreshToken: rt })
      } catch {
        /* 忽略：本地登出照常进行 */
      }
    }
    tokenStore.clearAll()
    this.state.user = null
    this.state.ready = true
    this.ctx.emit('auth:changed', null)
  }

  /** 启动时恢复会话 */
  async restore() {
    if (!tokenStore.get()) {
      this.state.ready = true
      return
    }
    try {
      this.state.user = await http.get<UserProfile>('/api/me')
      if (this.state.user) {
        // 刷新后对齐最新能力目录与服务端记忆（失败不阻塞）
        void (this.ctx.get('catalog') as CatalogService).load().catch(() => {})
        void (this.ctx.get('settings') as SettingsService).pullFromServer().catch(() => {})
        // 登录态恢复后尽早预载会话列表（ChatView 挂载后还会再兜底一次）
        void (this.ctx.get('session') as SessionService).loadAll().catch(() => {})
      }
    } catch {
      tokenStore.clear()
      this.state.user = null
    } finally {
      this.state.ready = true
    }
  }
}

// ---------------------------------------------------------------- 能力目录（个人可见范围，服务端按角色过滤）

export class CatalogService extends Service {
  state = reactive({
    prompts: [] as { id: string; name: string; description?: string; summary?: string }[],
    mcps: [] as {
      id: string
      name: string
      description?: string
      transport: string
      endpoint?: string
      items: { id: string; kind: string; name: string; description?: string }[]
    }[],
    skills: [] as { id: string; name: string; description?: string; summary?: string; metaToolName: string }[],
    providers: [] as {
      id: string
      name: string
      kind: string
      isHealthy: boolean
      models: { id: string; name: string; isVision: boolean; contextWindow: number; priceInPer1K: number; priceOutPer1K: number }[]
    }[],
    loaded: false,
  })

  constructor(ctx: Context) {
    super(ctx, 'catalog')
  }

  async load() {
    const data = await http.get<{
      prompts: { id: string; name: string; description?: string; summary?: string }[]
      mcps: {
        id: string
        name: string
        description?: string
        transport: string
        endpoint?: string
        items: { id: string; kind: string; name: string; description?: string }[]
      }[]
      skills: { id: string; name: string; description?: string; summary?: string; metaToolName: string }[]
      providers: {
        id: string
        name: string
        kind: string
        isHealthy: boolean
        models: { id: string; name: string; isVision: boolean; contextWindow: number; priceInPer1K: number; priceOutPer1K: number }[]
      }[]
    }>('/api/me/catalog')
    Object.assign(this.state, data, { loaded: true })
  }
}

// ---------------------------------------------------------------- 会话

export class SessionService extends Service {
  state = reactive({
    sessions: [] as ChatSessionDto[],
    currentId: null as string | null,
    loading: false,
    sidebarCollapsed: false,
    /** 当前用户可用的工作空间（角色绑定派生） */
    workspaces: [] as WorkspaceDto[],
  })

  constructor(ctx: Context) {
    super(ctx, 'session')
    try {
      this.state.sidebarCollapsed = localStorage.getItem('nextchats.sidebar') === '1'
    } catch {
      /* 忽略 */
    }
  }

  get current(): ChatSessionDto | undefined {
    return this.state.sessions.find((s) => s.id === this.state.currentId)
  }

  /**
   * 会话深链接：/?session=<id> 直接打开该会话（外部 Agent 委派后把链接给人看）。
   * 会话不存在或不属于当前账号时静默忽略（后端已按账号过滤）；处理后清掉 query 保持 URL 干净。
   */
  private applyDeepLink(): boolean {
    try {
      const url = new URL(window.location.href)
      const sid = url.searchParams.get('session')
      if (!sid) return false
      const found = this.state.sessions.find((s) => s.id.toLowerCase() === sid.toLowerCase())
      if (!found) return false
      this.select(found.id)
      url.searchParams.delete('session')
      window.history.replaceState({}, '', `${url.pathname}${url.search}${url.hash}`)
      return true
    } catch {
      return false
    }
  }

  async loadAll() {
    // 幂等重入：并发/重复调用都真实执行（fetch 幂等），不做 loading 去重，
    // 避免“某次调用被跳过”导致侧栏永不出现
    this.state.loading = true
    try {
      this.state.sessions = await http.get<ChatSessionDto[]>('/api/chat/sessions')
      if (!this.applyDeepLink() && !this.state.currentId && this.state.sessions.length > 0) {
        this.select(this.state.sessions[0].id)
      }
    } catch (err) {
      console.error('[session] loadAll failed, retrying once:', err)
      // 瞬时网络/服务波动：短暂等待后重试一次
      await new Promise((r) => setTimeout(r, 900))
      try {
        this.state.sessions = await http.get<ChatSessionDto[]>('/api/chat/sessions')
        if (!this.applyDeepLink() && !this.state.currentId && this.state.sessions.length > 0) {
          this.select(this.state.sessions[0].id)
        }
      } catch (err2) {
        console.error('[session] loadAll retry failed:', err2)
        /* 重试仍失败：静默保留空列表，侧栏提供手动刷新 */
      }
    } finally {
      this.state.loading = false
    }
  }

  async ensureSession() {
    if (this.state.sessions.length === 0 || !this.state.currentId) {
      const session = await http.post<ChatSessionDto>('/api/chat/sessions', { title: '' })
      this.state.sessions.unshift(session)
      this.select(session.id)
    }
    return this.current!
  }

  select(id: string | null) {
    this.state.currentId = id
    this.ctx.emit('session:current-changed', id)
  }

  async create() {
    const session = await http.post<ChatSessionDto>('/api/chat/sessions', { title: '' })
    this.state.sessions.unshift(session)
    this.select(session.id)
  }

  async rename(id: string, title: string) {
    await http.put(`/api/chat/sessions/${id}`, { title })
    const found = this.state.sessions.find((s) => s.id === id)
    if (found) found.title = title
  }

  /** 置顶/取消置顶会话（后端负责排序，置顶后刷新列表：置顶区置顶优先） */
  async pin(id: string, pinned: boolean) {
    await http.put(`/api/chat/sessions/${id}/pin`, { pinned })
    const found = this.state.sessions.find((s) => s.id === id)
    if (found) {
      found.isPinned = pinned
      found.pinnedAt = pinned ? new Date().toISOString() : null
      this.state.sessions = [...this.state.sessions].sort((a, b) => {
        if (!!a.isPinned !== !!b.isPinned) return a.isPinned ? -1 : 1
        if (a.isPinned) return new Date(b.pinnedAt ?? b.updatedAt).getTime() - new Date(a.pinnedAt ?? a.updatedAt).getTime()
        return new Date(b.lastMessageAt ?? b.updatedAt).getTime() - new Date(a.lastMessageAt ?? a.updatedAt).getTime()
      })
    }
  }

  async remove(id: string) {
    await http.delete(`/api/chat/sessions/${id}`)
    this.state.sessions = this.state.sessions.filter((s) => s.id !== id)
    if (this.state.currentId === id) {
      this.select(this.state.sessions[0]?.id ?? null)
    }
    this.ctx.get('chat')?.clearSessionCache?.(id)
  }

  toggleSidebar() {
    this.state.sidebarCollapsed = !this.state.sidebarCollapsed
    localStorage.setItem('nextchats.sidebar', this.state.sidebarCollapsed ? '1' : '0')
  }

  // ---------- 工作空间（编码会话） ----------
  async loadWorkspaces() {
    try {
      this.state.workspaces = await http.get<WorkspaceDto[]>('/api/chat/workspaces')
    } catch (err) {
      console.error('[session] loadWorkspaces failed:', err)
      this.state.workspaces = []
    }
  }

  /** 绑定/解除当前会话工作空间（null=普通聊天）；成功后同步本地会话对象 */
  async setWorkspace(sessionId: string, workspaceId: string | null) {
    const r = await http.put<{ workspaceId: string | null }>(`/api/chat/sessions/${sessionId}/workspace`, { workspaceId })
    const found = this.state.sessions.find((s) => s.id === sessionId)
    if (found) found.workspaceId = r.workspaceId ?? null
    return r.workspaceId ?? null
  }
}

// ---------------------------------------------------------------- 聊天（SSE 流式 + 可折叠思考 + 中断）

export class ChatService extends Service {
  /** 每个历史窗口的消息条数（尾部优先加载；向上滚动再补） */
  static readonly HISTORY_WINDOW = 60

  state = reactive({
    /** sessionId → 消息列表（含进行中的流式消息；已加载窗口，可继续向上补） */
    messages: {} as Record<string, UiMessage[]>,
    /** 是否为派生值：streamingSids 非空即 true（保持字段名兼容旧消费方） */
    streaming: false,
    /** 当前正在流式推理的会话 id 集合（多会话可同时推理，互不影响） */
    streamingSids: [] as string[],
    /** 待用户审批的工具调用 */
    pendingApproval: null as {
      approvalId: string
      serverName: string
      toolName: string
      argumentsJson?: string
      messageId?: string
    } | null,
    /** 当前正在渲染的 assistant 消息（供流式刷新） */
    activeMessageId: null as string | null,
    /** 会话话题索引（user 提问）：话题导航条全量渲染用，按出现顺序 */
    topics: {} as Record<string, { id: string; title: string }[]>,
    /** sessionId → 是否存在更早的未加载消息（向上翻页可用） */
    moreBefore: {} as Record<string, boolean>,
  })

  private controllers = new Map<string, AbortController>()
  private historyLoaded = new Set<string>()
  private olderLoading = new Set<string>()
  /** 正在附着后台运行的会话（防止并发重复附着） */
  private attaching = new Set<string>()
  /** 会话话题懒加载去重（并发请求共享同一 Promise；失败不缓存，允许重试） */
  private topicPromises = new Map<string, Promise<{ id: string; title: string }[]>>()

  /** 记录/解除某会话的流式状态：streaming 与事件按集合派生，多会话并发互不覆盖 */
  private markStreaming(sid: string, on: boolean) {
    const sids = this.state.streamingSids
    const i = sids.indexOf(sid)
    if (on && i < 0) sids.push(sid)
    if (!on && i >= 0) sids.splice(i, 1)
    const any = sids.length > 0
    if (this.state.streaming !== any) {
      this.state.streaming = any
      this.ctx.emit('chat:streaming-changed', any)
    }
  }

  /** 指定会话当前是否正在流式推理 */
  isStreaming(sid: string | null): boolean {
    return !!sid && this.state.streamingSids.includes(sid)
  }

  constructor(ctx: Context) {
    super(ctx, 'chat')
    ctx.on('session:current-changed', (id) => {
      if (id && !this.historyLoaded.has(id)) {
        void this.loadHistory(id)
      }
      // 切到某会话时尝试附着后台运行（有运行则接上实时流，无运行则静默返回）
      if (id) void this.attach(id)
    })
  }

  messagesOf(sessionId: string | null): UiMessage[] {
    if (!sessionId) return []
    return this.state.messages[sessionId] ?? []
  }

  /**
   * 附着一个后台运行（NC-5）：网页打开会话时若发现服务端有运行中的任务，
   * 就接上它的 SSE（先回放已产生的事件，再继续实时），实现"逐字实时看到进展"。
   * 注意：用户消息在运行开始时就已落库，这里**只**建立 pending 助手消息，不新建用户气泡。
   */
  async attach(sid: string): Promise<void> {
    // 本页已有本地流（自己刚发的提问）→ 不重复附着
    if (this.controllers.has(sid)) return
    if (this.attaching.has(sid)) return
    this.attaching.add(sid)

    let snap: {
      active?: boolean
      runId?: string | null
      clientMessageId?: string | null
      lastSeq?: number
      replayable?: boolean
    } | null = null
    try {
      snap = await http.get(`/api/chat/sessions/${sid}/run`)
    } catch {
      this.attaching.delete(sid)
      return
    }
    if (!snap?.active) {
      this.attaching.delete(sid)
      return
    }

    // 历史基线（含已落库的 user 消息）；未加载时才真正请求
    await this.loadHistory(sid)

    const list = this.messagesOf(sid)
    const clientMessageId = snap.clientMessageId ?? undefined
    let existing = clientMessageId
      ? list.find((m) => m.role === 'assistant' && m.clientMessageId === clientMessageId)
      : undefined
    if (!existing) {
      const fresh = emptyAssistant()
      fresh.clientMessageId = clientMessageId
      list.push(fresh)
      existing = list[list.length - 1] as UiMessage
    }
    const pending = existing
    const controller = new AbortController()
    this.controllers.set(sid, controller)
    this.markStreaming(sid, true)
    this.state.activeMessageId = pending.id
    this.attaching.delete(sid)

    const onEvent = (ev: Record<string, unknown>) => this.applyEvent(sid, pending, ev as unknown as AgentEventDto)
    try {
      await streamGet(`/api/chat/sessions/${sid}/stream?after=0`, onEvent, controller.signal)
      if (pending.status === 'sending') pending.status = 'complete'
    } catch (err) {
      const name = (err as { name?: string })?.name
      if (name !== 'AbortError') {
        const e = err as { code?: string; message?: string }
        // 运行恰好在查询与订阅之间结束 / 缓冲超限 → 回退为重新拉历史
        if (e.code === 'RUN_NOT_FOUND' || e.code === 'RUN_NOT_REPLAYABLE') {
          this.historyLoaded.delete(sid)
        } else {
          pending.status = 'failed'
          ;(this.ctx.get('notify') as NotifyService).error(translateError(e.code, e.message ?? ''), e.code)
        }
      }
    } finally {
      this.markStreaming(sid, false)
      this.controllers.delete(sid)
      this.state.activeMessageId = null
      pending.live = false
      const sessionService2 = this.ctx.get('session') as SessionService
      if (sessionService2.state.currentId === sid) {
        this.historyLoaded.delete(sid)
        void this.loadHistory(sid)
      }
    }
  }

  async loadHistory(sessionId: string) {
    if (this.historyLoaded.has(sessionId)) return
    try {
      const [page, topics] = await Promise.all([
        http.get<{ items: ChatMessageDto[]; more: boolean }>(`/api/chat/sessions/${sessionId}/messages?limit=${ChatService.HISTORY_WINDOW}`),
        http.get<{ id: string; title: string }[]>(`/api/chat/sessions/${sessionId}/topics`).catch(() => null),
      ])
      const list = (page.items ?? []).map((m) => this.fromDto(m)).filter((m) => m.role !== 'system' || m.content?.length) ?? []
      this.state.messages[sessionId] = list
      this.state.moreBefore[sessionId] = page.more === true
      if (topics) this.state.topics[sessionId] = topics
      this.historyLoaded.add(sessionId)
    } catch {
      /* 历史加载失败不阻塞 */
    }
  }

  /**
   * 会话话题索引懒加载（按会话缓存于 state.topics；与 loadHistory 共用同一份数据）。
   * 侧栏会话搜索“按话题问题模糊匹配”时用：仅对候选会话逐个拉取一次，并做并发去重。
   */
  async loadTopics(sessionId: string): Promise<{ id: string; title: string }[]> {
    const cached = this.state.topics[sessionId]
    if (cached) return cached
    const inflight = this.topicPromises.get(sessionId)
    if (inflight) return inflight
    const p = http
      .get<{ id: string; title: string }[]>(`/api/chat/sessions/${sessionId}/topics`)
      .then((topics) => {
        this.state.topics[sessionId] = topics
        return topics
      })
      .finally(() => this.topicPromises.delete(sessionId))
    this.topicPromises.set(sessionId, p)
    return p
  }

  /** 向上翻页：加载当前已加载窗口之前的一个窗口（前插）。
   * 返回是否加载了更多且仍有更早数据（false 表示已到最早或加载中/失败）。
   */
  async loadOlder(sessionId: string): Promise<boolean> {
    const list = this.state.messages[sessionId] ?? []
    const first = list[0]
    if (!this.state.moreBefore[sessionId] || !first || this.olderLoading.has(sessionId)) return false
    this.olderLoading.add(sessionId)
    try {
      const page = await http.get<{ items: ChatMessageDto[]; more: boolean }>(
        `/api/chat/sessions/${sessionId}/messages?limit=${ChatService.HISTORY_WINDOW}&beforeId=${encodeURIComponent(first.id)}`,
      )
      const added = (page.items ?? []).map((m) => this.fromDto(m)).filter((m) => m.role !== 'system' || m.content?.length)
      const seen = new Set(list.map((m) => m.id))
      const fresh = added.filter((m) => !seen.has(m.id))
      if (fresh.length > 0) this.state.messages[sessionId] = [...fresh, ...list]
      this.state.moreBefore[sessionId] = page.more === true
      return fresh.length > 0 && page.more === true
    } catch {
      return false
    } finally {
      this.olderLoading.delete(sessionId)
    }
  }

  /** 连续加载更早窗口，直到目标话题（user 提问）消息已加载（供话题导航条跳转未加载话题） */
  async ensureLoadedUntil(sessionId: string, topicId: string): Promise<boolean> {
    for (;;) {
      const list = this.state.messages[sessionId] ?? []
      if (list.some((m) => m.id === topicId)) return true
      const more = await this.loadOlder(sessionId)
      if (!more) return (this.state.messages[sessionId] ?? []).some((m) => m.id === topicId)
    }
  }

  /** 是否有正在进行的向上翻页请求 */
  isOlderLoading(sessionId: string): boolean {
    return this.olderLoading.has(sessionId)
  }

  /** 后端持久化的 toolTrace 结构 → 前端 ToolCard（字段名/类型不同，历史消息据此恢复折叠卡片） */
  private normalizeToolTrace(raw: unknown, idx: number): ToolCard {
    const r = (raw ?? {}) as Record<string, unknown>
    const args = r['args']
    let argumentsJson: string | undefined
    if (typeof args === 'string') argumentsJson = args
    else if (args != null) {
      try { argumentsJson = JSON.stringify(args) } catch { /* 忽略 */ }
    }
    return {
      key: `${String(r['server'] ?? '')}.${String(r['tool'] ?? 'tool')}.${idx}`,
      serverName: r['server'] as string | undefined,
      toolName: (r['tool'] as string) ?? 'tool',
      argumentsJson,
      approvalId: r['approvalId'] as string | undefined,
      approvalStatus: r['approvalStatus'] as ToolCard['approvalStatus'] | undefined,
      status: r['success'] === false ? 'error' : r['success'] === true ? 'ok' : 'running',
      resultPreview: r['preview'] as string | undefined,
      errorCode: r['errorCode'] as string | undefined,
      durationMs: typeof r['durationMs'] === 'number' ? (r['durationMs'] as number) : undefined,
      outputBefore: typeof r['outputBefore'] === 'number' ? (r['outputBefore'] as number) : undefined,
    }
  }

  private fromDto(m: ChatMessageDto): UiMessage {
    let tools: ToolCard[] = []
    try {
      if (m.role === 'Assistant' && m.toolCallsJson) {
        const parsed = JSON.parse(m.toolCallsJson)
        if (Array.isArray(parsed)) tools = parsed.map((raw, i) => this.normalizeToolTrace(raw, i))
      }
    } catch {
      /* 忽略 */
    }
    let rounds: RoundSeg[] = []
    let teamRounds: TeamRoundSeg[] = []
    try {
      if ((m as { roundsJson?: string }).roundsJson) {
        const parsed = JSON.parse((m as { roundsJson?: string }).roundsJson!)
        if (Array.isArray(parsed)) {
          const first = parsed[0] as Record<string, unknown> | undefined
          // 团队协作形态：[{round, phase, engineerId, engineer, text}]；普通形态：{thinking, content, tools}
          if (first && typeof first['phase'] === 'string') {
            teamRounds = parsed.map((r) => {
              const row = r as Record<string, unknown>
              return {
                round: typeof row['round'] === 'number' ? (row['round'] as number) : 0,
                phase: String(row['phase'] ?? ''),
                engineerId: typeof row['engineerId'] === 'string' ? (row['engineerId'] as string) : undefined,
                engineer: typeof row['engineer'] === 'string' ? (row['engineer'] as string) : undefined,
                text: typeof row['text'] === 'string' ? (row['text'] as string) : '',
                thinking: typeof row['thinking'] === 'string' ? (row['thinking'] as string) : '',
                tools: Array.isArray(row['tools']) ? (row['tools'] as unknown[]).map((raw, k) => this.normalizeToolTrace(raw, k)) : [],
              }
            })
          } else {
            rounds = parsed.map((r, i) => ({
              key: 'r' + i,
              thinking: typeof (r as Record<string, unknown>)['thinking'] === 'string' ? (r as Record<string, string>)['thinking'] : '',
              content: typeof (r as Record<string, unknown>)['content'] === 'string' ? (r as Record<string, string>)['content'] : '',
              tools: Array.isArray((r as Record<string, unknown>)['tools']) ? ((r as Record<string, unknown[]>)['tools']).map((raw, k) => this.normalizeToolTrace(raw, k)) : [],
            }))
          }
        }
      }
    } catch {
      /* 忽略 */
    }
    // 旧锚点数据（roundBoundariesJson + tools.outputBefore，无 roundsJson）：推导成同构轮段，
    // 使旧多轮会话也按“第 N 轮思考 → 第 N 轮输出 → 第 N 轮工具结果”逐轮展示（不再顶部整块思考）
    if (!rounds.length) {
      try {
        const rb = (m as { roundBoundariesJson?: string }).roundBoundariesJson
        if (rb) {
          const parsed = JSON.parse(rb)
          if (Array.isArray(parsed)) {
            const anchors = parsed.filter(
              (r) => r && typeof (r as Record<string, unknown>)['textBefore'] === 'number' && typeof (r as Record<string, unknown>)['reasoningBefore'] === 'number',
            ) as { textBefore: number; reasoningBefore: number }[]
            if (anchors.length) {
              const content = m.content ?? ''
              const reasoning = m.reasoning ?? ''
              rounds = anchors.map((r, i) => {
                const next = anchors[i + 1]
                return {
                  key: 'r' + i,
                  thinking: reasoning.slice(r.reasoningBefore, next ? next.reasoningBefore : reasoning.length),
                  content: content.slice(r.textBefore, next ? next.textBefore : content.length),
                  tools: [],
                }
              })
              // 工具卡归属发起轮：工具在该轮响应末尾发起，outputBefore == 下一轮起点（textBefore）→ 归前一轮
              for (const t of tools) {
                const ob = t.outputBefore
                let idx = ob == null ? rounds.length - 1 : -1
                if (ob != null) {
                  for (let k = 0; k < anchors.length; k++) if (anchors[k].textBefore < ob) idx = k
                }
                idx = Math.max(0, idx)
                if (rounds[idx]) rounds[idx].tools.push(t)
              }
            }
          }
        }
      } catch {
        /* 忽略 */
      }
    }
    // 服务端持久化的图片附件（[{fileName,mimeType,url}] → 渲染走 url；与内存 pending 的 base64 形态并存）
    let images: NonNullable<UiMessage['images']> | undefined
    try {
      const aj = (m as { attachmentsJson?: string }).attachmentsJson
      if (aj) {
        const parsed = JSON.parse(aj)
        if (Array.isArray(parsed)) {
          images = parsed.map((a) => ({
            fileName: String((a as Record<string, unknown>)['fileName'] ?? ''),
            mimeType: String((a as Record<string, unknown>)['mimeType'] ?? ''),
            url: String((a as Record<string, unknown>)['url'] ?? ''),
          }))
        }
      }
    } catch {
      /* 忽略 */
    }
    return {
      id: m.id,
      role: m.role === 'Assistant' ? 'assistant' : m.role === 'User' ? 'user' : 'system',
      content: m.content ?? '',
      reasoning: m.reasoning ?? '',
      thinkingOpen: false,
      tools,
      contextNotes: parseContextNotes((m as { contextNotesJson?: string }).contextNotesJson),
      rounds,
      teamRounds,
      status: (m.status === 'Complete' ? 'complete' : m.status === 'Stopped' ? 'stopped' : m.status === 'Failed' ? 'failed' : 'sending') as UiMessageStatus,
      live: false,
      model: m.model,
      // 历史消息：指标已落库，刷新后同样可查看完整 Token 明细
      usage: {
        promptTokens: m.promptTokens ?? 0,
        completionTokens: m.completionTokens ?? 0,
        reasoningTokens: m.reasoningTokens ?? 0,
        cacheTokens: m.cacheTokens ?? 0,
        totalTokens: (m.promptTokens ?? 0) + (m.completionTokens ?? 0),
        rounds: m.rounds ?? 0,
        tools: m.toolCalls ?? 0,
        cost: m.cost ?? 0,
        ttftMs: m.ttftMs ?? 0,
        totalMs: m.totalMs ?? 0,
        ocrMs: m.ocrMs ?? 0,
        subAgentCount: m.subAgentCount ?? 0,
        subAgentInputTokens: m.subAgentInputTokens ?? 0,
        subAgentOutputTokens: m.subAgentOutputTokens ?? 0,
        plannerInputTokens: m.plannerInputTokens ?? 0,
        plannerOutputTokens: m.plannerOutputTokens ?? 0,
      },
      images,
      createdAt: new Date(m.createdAt).getTime(),
    }
  }

  clearSessionCache(sessionId: string) {
    delete this.state.messages[sessionId]
    delete this.state.topics[sessionId]
    delete this.state.moreBefore[sessionId]
    this.historyLoaded.delete(sessionId)
    this.topicPromises.delete(sessionId)
  }

  async send(
    text: string,
    images?: { fileName?: string; mimeType?: string; base64: string }[],
    thinking?: { enabled: boolean; effort: string },
  ) {
    const sessionService = this.ctx.get('session') as SessionService
    const session = await sessionService.ensureSession()
    const list = this.messagesOf(session.id)

    const userMsg: UiMessage = {
      id: uid(),
      role: 'user',
      content: text,
      reasoning: '',
      thinkingOpen: false,
      tools: [],
      contextNotes: [],
      rounds: [],
      teamRounds: [],
      status: 'complete',
      live: false,
      images,
      createdAt: Date.now(),
    }
    const clientMessageId = uid()
    let pending = emptyAssistant()
    pending.clientMessageId = clientMessageId
    list.push(userMsg, pending)
    // 改用经代理的引用：list 是响应式数组，元素访问返回代理；此后所有流式写入
    // （applyEvent/收尾状态）必须走代理才会触发 Vue 依赖 → 流式中轮布局/卡片实时更新
    pending = list[list.length - 1] as UiMessage
    this.state.activeMessageId = pending.id

    // 首次消息自动命名会话
    if (!session.title) {
      const title = text.replace(/\s+/g, ' ').slice(0, 20)
      if (title) {
        session.title = title
        void sessionService.rename(session.id, title).catch(() => undefined)
      }
    }

    await this.runStream(session.id, pending, text, images, thinking, clientMessageId)
  }

  /** 话题级删除：删除该消息（含自身）及其后的所有消息 */
  async deleteFrom(messageId: string) {
    const sessionService = this.ctx.get('session') as SessionService
    const sid = sessionService.state.currentId
    if (!sid) return
    try {
      await http.delete(`/api/chat/sessions/${sid}/messages/${messageId}`)
    } catch (e) {
      ;(this.ctx.get('notify') as NotifyService).error((e as { message?: string }).message ?? '', (e as { code?: string }).code)
      return
    }
    this.historyLoaded.delete(sid)
    await this.loadHistory(sid)
  }

  /**
   * 话题级重新生成：截断该 assistant 消息（含自身）及其后，保留对应 user 提问，
   * 以该提问为输入原地流式重跑本轮（后端不追加重复 user 消息）。
   */
  async regenerate(messageId: string) {
    const sessionService = this.ctx.get('session') as SessionService
    const sid = sessionService.state.currentId
    if (!sid) return
    const list = this.messagesOf(sid)
    const idx = list.findIndex((m) => m.id === messageId)
    if (idx < 0) return
    let topic: UiMessage | undefined
    for (let i = idx - 1; i >= 0; i--) {
      if (list[i].role === 'user') {
        topic = list[i]
        break
      }
    }
    const text = topic?.content?.trim()
    const topicId = topic?.id
    if (!text || !topicId) return

    try {
      await http.delete(`/api/chat/sessions/${sid}/messages/${messageId}`)
    } catch (e) {
      ;(this.ctx.get('notify') as NotifyService).error((e as { message?: string }).message ?? '', (e as { code?: string }).code)
      return
    }
    // 内存截断：删除该条起（含）之后
    list.splice(idx)
    const clientMessageId = uid()
    let pending = emptyAssistant()
    pending.clientMessageId = clientMessageId
    list.push(pending)
    pending = list[list.length - 1] as UiMessage
    this.state.activeMessageId = pending.id
    await this.runStream(sid, pending, text, undefined, undefined, clientMessageId, topicId)
  }

  // ================= 团队协作（Team Review） =================

  /** 读取会话团队配置（含工程师；会话不存在/请求失败返回 null） */
  async fetchTeamConfig(sid: string): Promise<TeamConfigDto | null> {
    try {
      const cfg = await http.get<TeamConfigDto>(`/api/chat/sessions/${sid}/team`)
      if (!cfg || !Array.isArray(cfg.engineers)) return null
      return cfg
    } catch {
      return null
    }
  }

  /** 保存会话团队配置（整体替换工程师；成功时同步本地会话 teamMode） */
  async saveTeamConfig(sid: string, cfg: TeamConfigUpsert): Promise<TeamConfigDto> {
    const dto = await http.put<TeamConfigDto>(`/api/chat/sessions/${sid}/team`, cfg)
    const sessionService = this.ctx.get('session') as SessionService
    const session = sessionService.state.sessions.find((s) => s.id === sid)
    if (session) {
      session.teamMode = dto.enabled
      session.teamConfigJson = JSON.stringify({
        maxRounds: dto.maxRounds,
        parallel: dto.parallel,
        stopOnConsensus: dto.stopOnConsensus,
        maxParallel: dto.maxParallel,
      })
    }
    return dto
  }

  /** 团队协作发送：用户提问走 责任→建议（并行隔离）→评估 迭代（仅团队模式会话使用） */
  async sendTeam(text: string) {
    const sessionService = this.ctx.get('session') as SessionService
    const session = await sessionService.ensureSession()
    const list = this.messagesOf(session.id)

    const userMsg: UiMessage = {
      id: uid(),
      role: 'user',
      content: text,
      reasoning: '',
      thinkingOpen: false,
      tools: [],
      contextNotes: [],
      rounds: [],
      teamRounds: [],
      status: 'complete',
      live: false,
      createdAt: Date.now(),
    }
    const clientMessageId = uid()
    let pending = emptyAssistant()
    pending.clientMessageId = clientMessageId
    list.push(userMsg, pending)
    pending = list[list.length - 1] as UiMessage
    this.state.activeMessageId = pending.id

    // 首次消息自动命名会话
    if (!session.title) {
      const title = text.replace(/\s+/g, ' ').slice(0, 20)
      if (title) {
        session.title = title
        void sessionService.rename(session.id, title).catch(() => undefined)
      }
    }

    await this.runTeamStream(session.id, pending, text, clientMessageId)
  }

  /** 团队流式主体：消费 team_* SSE 事件（结束/失败后同样刷新历史，保证持久化一致） */
  private async runTeamStream(sid: string, pending: UiMessage, text: string, clientMessageId?: string) {
    const controller = new AbortController()
    this.controllers.set(sid, controller)
    this.markStreaming(sid, true)

    const onEvent = (ev: Record<string, unknown>) => this.applyTeamEvent(sid, pending, ev as unknown as AgentEventDto)

    try {
      await streamPost(
        `/api/chat/sessions/${sid}/team/stream`,
        { message: text, clientMessageId },
        onEvent,
        controller.signal,
      )
      if (pending.status === 'sending') pending.status = 'complete'
    } catch (err) {
      const isAbort = (err as { name?: string })?.name === 'AbortError'
      if (isAbort) {
        pending.status = 'stopped'
      } else {
        pending.status = 'failed'
        const e = err as { code?: string; message?: string }
        ;(this.ctx.get('notify') as NotifyService).error(translateError(e.code, e.message ?? ''), e.code)
      }
    } finally {
      this.markStreaming(sid, false)
      this.controllers.delete(sid)
      this.state.activeMessageId = null
      pending.live = false
      const sessionService = this.ctx.get('session') as SessionService
      if (sessionService.state.currentId === sid) {
        this.historyLoaded.delete(sid)
        void this.loadHistory(sid)
      }
    }
  }

  /** 定位团队事件所属段（同轮+同阶段+同工程师，向后查找 —— 并行建议流交错时也能归位） */
  private findTeamSeg(ev: AgentEventDto, proxied: UiMessage): TeamRoundSeg | undefined {
    const segs = proxied.teamRounds
    if (!Array.isArray(segs)) return undefined
    const round = ev.teamRound ?? 0
    const phase = ev.teamPhase ?? ''
    const engId = ev.engineerId ?? undefined
    for (let i = segs.length - 1; i >= 0; i--) {
      const s = segs[i]
      if (s.round === round && s.phase === phase && (s.engineerId ?? undefined) === engId) return s
    }
    return undefined
  }

  private applyTeamEvent(sessionId: string, pending: UiMessage, ev: AgentEventDto) {    const list = this.state.messages[sessionId]
    const proxied =
      Array.isArray(list) && list.some((m) => m.id === pending.id || m.clientMessageId === pending.clientMessageId)
        ? (list.find((m) => m.id === pending.id || m.clientMessageId === pending.clientMessageId) as UiMessage)
        : pending
    switch (ev.kind) {
      case 'team_start':
        if (!Array.isArray(proxied.teamRounds)) proxied.teamRounds = []
        else proxied.teamRounds.length = 0
        break
      case 'team_text':
        proxied.teamRounds.push({
          round: ev.teamRound ?? 0,
          phase: ev.teamPhase ?? '',
          engineerId: ev.engineerId ?? undefined,
          engineer: ev.engineer ?? undefined,
          text: ev.text ?? '',
          thinking: '',
          tools: [],
        })
        break
      case 'team_think_delta': {
        // 推理过程增量：追加到同轮+同阶段+同工程师的段（并行流可能交错，向后查找）
        const segs = proxied.teamRounds
        const round = ev.teamRound ?? 0
        const phase = ev.teamPhase ?? ''
        const engId = ev.engineerId ?? undefined
        const delta = ev.text ?? ''
        if (Array.isArray(segs)) {
          let target: TeamRoundSeg | undefined
          for (let i = segs.length - 1; i >= 0; i--) {
            const s = segs[i]
            if (s.round === round && s.phase === phase && (s.engineerId ?? undefined) === engId) {
              target = s
              break
            }
          }
          if (target) target.thinking = (target.thinking ?? '') + delta
          else segs.push({ round, phase, engineerId: engId, engineer: ev.engineer ?? undefined, text: '', thinking: delta, tools: [] })
        }
        break
      }
      case 'team_tool_start': {
        // 工程师工具调用开始：在对应段追加一张 running 工具卡（与普通聊天 tool_start 同结构）
        const seg = this.findTeamSeg(ev, proxied)
        if (seg) {
          const card: ToolCard = {
            key: `${seg.round}:${seg.phase}:${seg.engineerId ?? seg.engineer ?? ''}.${ev.toolCallId ?? seg.tools.length}`,
            serverName: ev.serverName,
            toolName: ev.toolName ?? 'tool',
            argumentsJson: ev.argumentsJson,
            status: 'running',
            callId: ev.toolCallId ?? 0,
          }
          seg.tools.push(card)
        }
        break
      }
      case 'team_tool_result': {
        // 工具调用结果（成功/失败统一事件）：更新对应段内匹配的工具卡
        const seg = this.findTeamSeg(ev, proxied)
        if (seg) {
          const card = seg.tools.find((t) => t.status === 'running' && t.callId === ev.toolCallId)
            ?? seg.tools[seg.tools.length - 1]
          if (card) {
            card.status = ev.success ? 'ok' : 'error'
            card.resultPreview = ev.resultPreview
            card.errorCode = ev.errorCode
            card.durationMs = ev.durationMs
          }
        }
        break
      }
      case 'team_delta': {
        // 流式增量：找同轮+同阶段+同工程师的最近一段追加；并行流可能交错，向后查找
        const segs = proxied.teamRounds
        const round = ev.teamRound ?? 0
        const phase = ev.teamPhase ?? ''
        const engId = ev.engineerId ?? undefined
        const delta = ev.text ?? ''
        if (Array.isArray(segs)) {
          let target: TeamRoundSeg | undefined
          for (let i = segs.length - 1; i >= 0; i--) {
            const s = segs[i]
            if (s.round === round && s.phase === phase && (s.engineerId ?? undefined) === engId) {
              target = s
              break
            }
          }
          if (target) target.text += delta
          else segs.push({ round, phase, engineerId: engId, engineer: ev.engineer ?? undefined, text: delta, thinking: '', tools: [] })
        }
        break
      }
      case 'team_end':
        proxied.content = ev.text ?? ''
        break
      case 'message_done':
        if (ev.messageId) proxied.id = ev.messageId
        break
      case 'done': {
        proxied.status = 'complete'
        proxied.model = ev.model
        if (ev.totalTokens != null) {
          proxied.usage = {
            promptTokens: ev.promptTokens ?? 0,
            completionTokens: ev.completionTokens ?? 0,
            reasoningTokens: ev.reasoningTokens ?? 0,
            cacheTokens: ev.cacheTokens ?? 0,
            totalTokens: ev.totalTokens ?? 0,
            rounds: ev.rounds ?? 0,
            tools: ev.toolCalls ?? 0,
            cost: ev.cost ?? 0,
            ttftMs: ev.ttftMs ?? 0,
            totalMs: ev.totalMs ?? 0,
            ocrMs: ev.ocrMs ?? 0,
            subAgentCount: ev.subAgentCount ?? 0,
            subAgentInputTokens: ev.subAgentInputTokens ?? 0,
            subAgentOutputTokens: ev.subAgentOutputTokens ?? 0,
            plannerInputTokens: ev.plannerInputTokens ?? 0,
            plannerOutputTokens: ev.plannerOutputTokens ?? 0,
          }
        }
        break
      }
      case 'error': {
        if (ev.code === 'INTERRUPTED') {
          proxied.status = 'stopped'
        } else {
          proxied.status = 'failed'
          ;(this.ctx.get('notify') as NotifyService).error(ev.message ?? i18n.global.t('err.UNKNOWN'), ev.code)
        }
        break
      }
      default:
        break
    }
  }

  /** 流式主体：推送 pending 回复并消费 SSE 事件（send 与 regenerate 共用） */
  private async runStream(
    sid: string,
    pending: UiMessage,
    text: string,
    images?: { fileName?: string; mimeType?: string; base64: string }[],
    thinking?: { enabled: boolean; effort: string },
    clientMessageId?: string,
    regenerateFromMessageId?: string,
  ) {
    const settings = (this.ctx.get('settings') as SettingsService).state.chat
    const controller = new AbortController()
    this.controllers.set(sid, controller)
    this.markStreaming(sid, true)

    const onEvent = (ev: Record<string, unknown>) => this.applyEvent(sid, pending, ev as unknown as AgentEventDto)

    try {
      await streamPost(
        '/api/chat/stream',
        {
          sessionId: sid,
          message: text,
          images: images?.map((i) => ({ fileName: i.fileName ?? undefined, mimeType: i.mimeType ?? undefined, base64: i.base64 })),
          clientMessageId,
          providerId: settings.providerId,
          modelId: settings.modelId,
          promptId: settings.promptId,
          mcpServerIds: settings.mcpServerIds,
          skillIds: settings.skillIds,
          thinkingEnabled: thinking?.enabled,
          thinkingEffort: thinking?.effort,
          regenerateFromMessageId,
        },
        onEvent,
        controller.signal,
      )
      if (pending.status === 'sending') pending.status = 'complete'
    } catch (err) {
      const isAbort = (err as { name?: string })?.name === 'AbortError'
      if (isAbort) {
        pending.status = 'stopped'
      } else {
        pending.status = 'failed'
        const e = err as { code?: string; message?: string }
        ;(this.ctx.get('notify') as NotifyService).error(translateError(e.code, e.message ?? ''), e.code)
      }
    } finally {
      this.markStreaming(sid, false)
      this.controllers.delete(sid)
      this.state.activeMessageId = null
      // 流已结束（成功/中断/失败）：解除打字机态。若本会话完成时不在当前窗口，
      // messages 会保留这条 live 消息（loadHistory 有 historyLoaded 守卫、切回不重载），
      // 不解除 live 会导致每次切回该会话时 MessageItem 重新挂载、从 0 逐字重放整条回答。
      pending.live = false
      // 流结束后，从服务端拉一次最新消息，保证持久化内容一致
      const sessionService2 = this.ctx.get('session') as SessionService
      if (sessionService2.state.currentId === sid) {
        this.historyLoaded.delete(sid)
        void this.loadHistory(sid)
      }
    }
  }

  private applyEvent(sessionId: string, pending: UiMessage, ev: AgentEventDto) {
    // 响应式写入：pending 在 send() 中创建后以原始对象 push 进响应式列表，直接改原始对象
    // 不会触发 Vue 依赖（rounds/computed 等只跟踪代理），导致流式中轮布局/卡片状态不更新。
    // 这里改经代理取出的同源消息（找不到时回落 pending 本身，保证事件仍被消费）。
    const list = this.state.messages[sessionId]
    const proxied =
      Array.isArray(list) && list.some((m) => m.id === pending.id || m.clientMessageId === pending.clientMessageId)
        ? (list.find((m) => m.id === pending.id || m.clientMessageId === pending.clientMessageId) as UiMessage)
        : pending
    switch (ev.kind) {
      case 'thinking_start':
        // 展开思考区；不要清空 proxied.reasoning —— 同一 AI 消息内多轮工具循环会产生多段思考，
        // 清空会让前一轮思考链从界面上"消失"（服务端也是聚合存储的，刷新后同样完整）
        proxied.thinkingOpen = true
        break
      case 'round_start':
        // 每轮开始（服务端每轮必发，含首轮）：开辟新一轮结构。
        // 后续 think/text/tool 事件依序落入当前轮 → 展示天然为“第 N 轮思考 → 第 N 轮输出 → 第 N 轮工具结果”。
        proxied.rounds.push({ key: 'r' + proxied.rounds.length, thinking: '', content: '', tools: [] })
        // 每轮开始立即展开思考区：真实模型首 token（TTFT）可能长达数秒，
        // 提前让“正在思考…”占位可见，避免用户以为没有响应
        proxied.thinkingOpen = true
        break
      case 'thinking_delta':
        proxied.reasoning += ev.text ?? ''
        {
          const seg = proxied.rounds[proxied.rounds.length - 1]
          if (seg) seg.thinking += ev.text ?? ''
        }
        break
      case 'thinking_end':
        proxied.thinkingOpen = false
        break
      case 'text_delta':
        if (proxied.thinkingOpen) proxied.thinkingOpen = false
        proxied.content += ev.text ?? ''
        {
          const seg = proxied.rounds[proxied.rounds.length - 1]
          if (seg) seg.content += ev.text ?? ''
        }
        break
      case 'tool_start': {
        const card: ToolCard = {
          key: `${ev.serverName ?? ''}.${ev.toolName ?? ''}.${proxied.tools.length}`,
          serverName: ev.serverName,
          toolName: ev.toolName ?? 'tool',
          argumentsJson: ev.argumentsJson,
          approvalId: ev.approvalId,
          approvalStatus: ev.approvalId ? 'pending' : undefined,
          status: 'running',
          callId: ev.toolCallId,
        }
        proxied.tools.push(card)
        // 卡片同时挂到当前轮（同一引用：tool_result/approval 更新为同步可见）→
        // 轮内“第 N 轮输出之后即显示第 N 轮工具卡”，与持久化 RoundsJson 结构一致
        {
          const seg = proxied.rounds[proxied.rounds.length - 1]
          if (seg) seg.tools.push(card)
        }
        if (ev.approvalId) {
          this.state.pendingApproval = {
            approvalId: ev.approvalId,
            serverName: ev.serverName ?? '',
            toolName: ev.toolName ?? 'tool',
            argumentsJson: ev.argumentsJson,
            messageId: proxied.id,
          }
        }
        break
      }
      case 'approval_updated': {
        const card = proxied.tools.find((t) => t.approvalId === ev.approvalId)
        if (card) card.approvalStatus = (ev.approvalStatus as ToolCard['approvalStatus']) ?? 'pending'
        if (ev.approvalStatus === 'approved' || ev.approvalStatus === 'rejected' || ev.approvalStatus === 'expired') {
          if (this.state.pendingApproval?.approvalId === ev.approvalId) this.state.pendingApproval = null
        }
        break
      }
      case 'tool_result':
      case 'tool_error': {
        // 精确配对：仅匹配"尚未完成"的卡。callId 每轮从 0 重新编号（事件不带轮次），
        // 若不忽略已完成卡，多轮任务的 tool_result 会错误配对到上一轮同 callId 的卡，
        // 导致本轮新卡永远停留在 running（刷新/切回后从历史重建才恢复正常）。
        const card = proxied.tools.find((t) => t.status === 'running' && t.callId != null && t.callId === ev.toolCallId)
          ?? proxied.tools.find((t) => t.status === 'running' && t.serverName === ev.serverName && t.toolName === ev.toolName)
        const target = card ?? proxied.tools[proxied.tools.length - 1]
        if (target) {
          target.status = ev.success ? 'ok' : 'error'
          target.resultPreview = ev.resultPreview
          target.errorCode = ev.errorCode
          target.durationMs = ev.durationMs
        }
        break
      }
      case 'message_done':
        if (ev.messageId) proxied.id = ev.messageId
        break
      case 'context': {
        const note = ev.text ?? ev.message
        if (note) proxied.contextNotes.push(note)
        break
      }
        break
      case 'error': {
        if (ev.code === 'INTERRUPTED') {
          proxied.status = 'stopped'
        } else {
          proxied.status = 'failed'
          ;(this.ctx.get('notify') as NotifyService).error(ev.message ?? i18n.global.t('err.UNKNOWN'), ev.code)
        }
        break
      }
      case 'done': {
        proxied.status = 'complete'
        proxied.model = ev.model
        if (ev.totalTokens != null) {
          proxied.usage = {
            promptTokens: ev.promptTokens ?? 0,
            completionTokens: ev.completionTokens ?? 0,
            reasoningTokens: ev.reasoningTokens ?? 0,
            cacheTokens: ev.cacheTokens ?? 0,
            totalTokens: ev.totalTokens ?? 0,
            rounds: ev.rounds ?? 0,
            tools: ev.toolCalls ?? 0,
            cost: ev.cost ?? 0,
            ttftMs: ev.ttftMs ?? 0,
            totalMs: ev.totalMs ?? 0,
            ocrMs: ev.ocrMs ?? 0,
            subAgentCount: ev.subAgentCount ?? 0,
            subAgentInputTokens: ev.subAgentInputTokens ?? 0,
            subAgentOutputTokens: ev.subAgentOutputTokens ?? 0,
            plannerInputTokens: ev.plannerInputTokens ?? 0,
            plannerOutputTokens: ev.plannerOutputTokens ?? 0,
          }
        }
        break
      }
      default:
        break
    }
  }

  /** 中断当前推理 */
  async interrupt() {
    const sessionService = this.ctx.get('session') as SessionService
    const session = sessionService.current
    if (!session) return
    void http.post(`/api/chat/sessions/${session.id}/interrupt`, {}).catch(() => undefined)
    this.controllers.get(session.id)?.abort()
  }

  /** 用户决策：批准/拒绝工具调用（走用户侧端点：普通用户也能决策，管理员同样可用） */
  async decideApproval(approvalId: string, decision: ApprovalDecision, reason?: string) {
    const res = await http.post<{ ok?: boolean; applied?: boolean }>(`/api/me/approvals/${approvalId}/decide`, {
      approved: decision === 'Approved',
      reason: reason ?? null,
    })
    // applied=false：库里已记录决策，但没有等待中的运行（运行已结束/重启）→ 提示用户
    if (res && res.applied === false) {
      ;(this.ctx.get('notify') as NotifyService).warning(translateError('APPROVAL_NO_RUN', ''))
    }
    if (this.state.pendingApproval?.approvalId === approvalId) this.state.pendingApproval = null
    // 更新本地卡片状态
    for (const list of Object.values(this.state.messages)) {
      for (const m of list) {
        const card = m.tools.find((t) => t.approvalId === approvalId)
        if (card) card.approvalStatus = decision === 'Approved' ? 'approved' : 'rejected'
      }
    }
  }
}

// ---------------------------------------------------------------- 3D 背景（Three.js 场景开关）

export class ThreeService extends Service {
  state = reactive({ enabled: true })

  constructor(ctx: Context) {
    super(ctx, 'three')
    try {
      const saved = localStorage.getItem('nextchats.three')
      if (saved !== null) this.state.enabled = saved === '1'
    } catch {
      /* 忽略 */
    }
    watch(
      () => this.state.enabled,
      (v) => {
        localStorage.setItem('nextchats.three', v ? '1' : '0')
        this.ctx.emit('three:toggled', v)
      },
    )
  }
}
