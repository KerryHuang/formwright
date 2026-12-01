using DynamicModules.Application.Common;
using DynamicModules.Application.Common.Localization;
using DynamicModules.Domain.Approvals;
using DynamicModules.Domain.ValueObjects;

namespace DynamicModules.Application.Dynamic.ApprovalService;

/// <summary>簽核定義與約束的錯誤訊息（設計 docs/superpowers/specs/2026-11-10-approval-workflow-design.md §4.3、§5.2、§9.2）。</summary>
public static class ApprovalMessages
{
    // ── 定義結構 ──
    /// <summary>執行期檢查（ApprovalRuntimeCheck）的原因：模組沒有狀態機；同一句三處共用。</summary>
    public const string NoWorkflowReason = "模組沒有狀態流程";
    public const string ShapeInvalid = "流程形狀只能是 sequence 或 graph";
    public static string WhenInvalid(string reason) => $"條件不正確：{reason}";
    public const string RejectToInvalidState = "退回狀態必須是狀態流程的狀態";
    public const string FallbackSourceInvalid = "備援簽核人只能是指定使用者、群組或主管";
    public const string TargetStateInvalid = "目標狀態必須是狀態流程的狀態，而且不是起始狀態";
    public const string DefinitionMissing = "缺少流程定義";
    public const string FlowKeyReserved = "流程代碼 order 是保留字，請改用其他代碼";
    public const string FlowNotPublished = "這條流程還沒有發布的版本，請先發布";
    /// <summary>目前版本已是流程圖格式的流程，存檔時不能換回關卡格式（U4）。</summary>
    public const string GraphCannotRevert = "這條流程已是流程圖格式，不能改回關卡格式";
    // ── 設計器草稿、發布與乾跑驗證（fg3a，J64–J67） ──
    public const string DraftConflict = "草稿已被其他人修改或這條流程的版本已變動，請重新載入，或選擇覆蓋";
    public static readonly string DraftTooLarge = $"流程圖草稿太大，不能超過 {ApprovalGraphLimits.MaxDraftBytes / 1024} KB";
    public const string DraftShapeInvalid = "設計器只接受流程圖格式（shape 必須是 graph）";
    public const string LayoutInvalid = "版面座標格式不正確：整段不超過 64 KB、節點代號合法、座標是 ±100000 以內的數字";
    public const string DraftOnlyUseDelete = "這條流程從未發布過，沒有可以回到的版本，請改用刪除流程";
    public const string FlowKeyTaken = "流程代碼已存在";
    public const string FlowNotInModule = "這條流程不屬於這個模組";
    // 名稱類的主詞；實際訊息由 RequiredTextGuard 依政策 locale.requiredText 組出。下面 *Required／EdgeLabelInvalid 是必填只有繁中（出廠值）時的訊息
    public const string NodeName = "節點名稱";
    public const string EdgeLabel = "連線標籤";
    public const string TemplateSubject = "通知範本的標題與內文都";
    public const string StageName = "關卡名稱";
    public static readonly string NodeNameRequired = Common.RequiredTextGuard.Message(NodeName, Common.PackageTextScope.RequiredLocales);
    public static readonly string EdgeLabelInvalid = Common.RequiredTextGuard.Message(EdgeLabel, Common.PackageTextScope.RequiredLocales);
    public static string NotifyRecipientsCount(int max) => MessageText.Get(null, MessageText.ApprovalNotifyRecipientsRange, max);
    public const string NotifyRecipientInvalid = "通知收件人的種類只能是 users、group、initiator、initiatorManager，而且只能帶該種類的參數";
    public static readonly string TemplateRequired = Common.RequiredTextGuard.Message(TemplateSubject, Common.PackageTextScope.RequiredLocales);
    public static string TemplateTooLong(int max) => MessageText.Get(null, MessageText.ApprovalTemplateLengthLimit, max);
    public static string TemplatePlaceholderUnknown(string text) => MessageText.Get(null, MessageText.ApprovalTemplatePlaceholderUnknown, text);
    public const string TemplateFieldInvalid = "通知範本引用的欄位必須是本模組表頭、啟用中的欄位";

    /// <summary>流程圖結構驗證（Domain ApprovalGraphValidator）的代碼對照；代碼與規則見流程圖設計 §9。數量上限的訊息要帶政策值。</summary>
    public static MessageRef GraphRef(string code, int maxApprovalNodes = 0, int maxBranches = 0) => code switch
    {
        "idInvalid" => MessageRef.Of(MessageText.ApprovalGraphIdInvalid),
        "idDuplicate" => MessageRef.Of(MessageText.ApprovalGraphIdDuplicate),
        "kindInvalid" => MessageRef.Of(MessageText.ApprovalGraphKindInvalid),
        "stagesNotAllowed" => MessageRef.Of(MessageText.ApprovalGraphStagesNotAllowed),
        "nodesMissing" => MessageRef.Of(MessageText.ApprovalGraphNodesMissing),
        "edgeEndpointMissing" => MessageRef.Of(MessageText.ApprovalGraphEdgeEndpointMissing),
        "selfLoop" => MessageRef.Of(MessageText.ApprovalGraphSelfLoop),
        "edgeDuplicate" => MessageRef.Of(MessageText.ApprovalGraphEdgeDuplicate),
        "attrNotAllowed" => MessageRef.Of(MessageText.ApprovalGraphAttrNotAllowed),
        "startCount" => MessageRef.Of(MessageText.ApprovalGraphStartCount),
        "endMissing" => MessageRef.Of(MessageText.ApprovalGraphEndMissing),
        "inCount" => MessageRef.Of(MessageText.ApprovalGraphInCount),
        "outCount" => MessageRef.Of(MessageText.ApprovalGraphOutCount),
        "unreachable" => MessageRef.Of(MessageText.ApprovalGraphUnreachable),
        "deadEnd" => MessageRef.Of(MessageText.ApprovalGraphDeadEnd),
        "cycle" => MessageRef.Of(MessageText.ApprovalGraphCycle),
        "defaultCount" => MessageRef.Of(MessageText.ApprovalGraphDefaultCount),
        "whenMissing" => MessageRef.Of(MessageText.ApprovalGraphWhenMissing),
        "orderInvalid" => MessageRef.Of(MessageText.ApprovalGraphOrderInvalid),
        "orderDuplicate" => MessageRef.Of(MessageText.ApprovalGraphOrderDuplicate),
        "defaultHasWhen" => MessageRef.Of(MessageText.ApprovalGraphDefaultHasWhen),
        "conditionAttrNotAllowed" => MessageRef.Of(MessageText.ApprovalGraphConditionAttrNotAllowed),
        "forkWithoutJoin" => MessageRef.Of(MessageText.ApprovalGraphForkWithoutJoin),
        "joinForkInvalid" => MessageRef.Of(MessageText.ApprovalGraphJoinForkInvalid),
        "joinModeInvalid" => MessageRef.Of(MessageText.ApprovalGraphJoinModeInvalid),
        "edgeIntoRegion" => MessageRef.Of(MessageText.ApprovalGraphEdgeIntoRegion),
        "edgeOutOfRegion" => MessageRef.Of(MessageText.ApprovalGraphEdgeOutOfRegion),
        "joinInEdgeOutside" => MessageRef.Of(MessageText.ApprovalGraphJoinInEdgeOutside),
        "branchesMerge" => MessageRef.Of(MessageText.ApprovalGraphBranchesMerge),
        "regionCross" => MessageRef.Of(MessageText.ApprovalGraphRegionCross),
        "endInRegion" => MessageRef.Of(MessageText.ApprovalGraphEndInRegion),
        "editableOverlap" => MessageRef.Of(MessageText.ApprovalGraphEditableOverlap),
        "approvalNodesNone" => MessageRef.Of(MessageText.ApprovalGraphApprovalNodesNone),
        "approvalNodesTooMany" => MessageRef.Of(MessageText.ApprovalApprovalNodesRange, maxApprovalNodes),
        "branchesTooMany" => MessageRef.Of(MessageText.ApprovalBranchLimit, maxBranches),
        "nodesTooMany" => MessageRef.Of(MessageText.ApprovalGraphNodesTooMany, ApprovalGraphLimits.MaxNodes),
        "edgesTooMany" => MessageRef.Of(MessageText.ApprovalGraphEdgesTooMany, ApprovalGraphLimits.MaxEdges),
        "nestingTooDeep" => MessageRef.Of(MessageText.ApprovalGraphNestingTooDeep, ApprovalGraphLimits.MaxNesting),
        // 警告 W1–W3（發布回應在 fg3 才帶出）
        "anyJoinWithoutApproval" => MessageRef.Of(MessageText.ApprovalGraphAnyJoinWithoutApproval),
        "defaultToEndWithoutApproval" => MessageRef.Of(MessageText.ApprovalGraphDefaultToEndWithoutApproval),
        "skipConditionOnConditionBranch" => MessageRef.Of(MessageText.ApprovalGraphSkipConditionOnConditionBranch),
        _ => MessageRef.Of(MessageText.ApprovalGraphOther, code)
    };
    /// <summary>同 <see cref="GraphRef"/> 的繁中，給套件格式驗證用。</summary>
    public static string Graph(string code, int maxApprovalNodes = 0, int maxBranches = 0) => GraphRef(code, maxApprovalNodes, maxBranches).Resolve(null);
    public static MessageRef StagesCountRef(int max, bool existing = false) => Limit(MessageText.ApprovalStagesCount, max, existing);
    public static string StagesCount(int max, bool existing = false) => StagesCountRef(max, existing).Resolve(null);
    public const string StageCodeInvalid = "關卡代號只能用小寫英文、數字、連字號，英文開頭，最多 40 字";
    public const string StageCodeDuplicate = "關卡代號不能重複";
    public static readonly string StageNameRequired = Common.RequiredTextGuard.Message(StageName, Common.PackageTextScope.RequiredLocales);
    public const string ModeInvalid = "簽核模式只能是 all 或 any";
    public const string SourceInvalid = "簽核人來源只能是 users、group、manager、userField、initiatorPick";
    public static MessageRef UsersCountRef(int max, bool existing = false) => Limit(MessageText.ApprovalUsersCount, max, existing);
    public static string UsersCount(int max, bool existing = false) => UsersCountRef(max, existing).Resolve(null);
    public const string UsersInvalid = "指定的使用者必須存在且啟用中";
    public const string GroupsInvalid = "群組至少要有一個，而且都必須存在";
    public static MessageRef ManagerLevelRef(int max, bool existing = false) => Limit(MessageText.ApprovalManagerLevelRange, max, existing);
    public static string ManagerLevel(int max, bool existing = false) => ManagerLevelRef(max, existing).Resolve(null);
    public const string UserFieldInvalid = "使用者欄位必須是本模組表頭、啟用中的使用者欄位";
    public const string UserFieldWithoutCandidates = "使用者欄位來源必須設定候選群組";
    public const string CandidateGroupsInvalid = "候選群組都必須存在";
    public const string PickCandidatesUnmatchedRemoved = "請至少選一個候選群組：這一關上一版的候選群組在開啟積木包時被略過。切換簽核人來源後略過提示不會再出現，但候選仍不能留空（留空代表任何使用者都可以被選為簽核人）";
    public static MessageRef PickRangeRef(int max, bool existing = false) => Limit(MessageText.ApprovalPickRange, max, existing);
    public static string PickRange(int max, bool existing = false) => PickRangeRef(max, existing).Resolve(null);
    public static MessageRef DueHoursRef(int max, bool existing = false) => Limit(MessageText.ApprovalDueHoursRange, max, existing);
    public static string DueHours(int max, bool existing = false) => DueHoursRef(max, existing).Resolve(null);

    /// <summary>只有既有流程（有舊版可比）才附「保留舊值」那句；新建流程沒有舊版，附了反而誤導。</summary>
    private static MessageRef Limit(string key, int max, bool existing) => existing
        ? MessageRef.Of(MessageText.ApprovalWithKeepOld, MessageRef.Of(key, max), MessageRef.Of(MessageText.ApprovalKeepOld))
        : MessageRef.Of(key, max);
    public const string OnEmptyInvalid = "找不到人時的處理只能是 fallback 或 skip";
    public const string OnEmptySkipUnmatched = "這一關的簽核人來源有對不上的群組，找不到人時只能交給備援簽核人，不能跳過";
    public const string EditableFieldInvalid =
        "可編輯欄位必須是本模組表頭、啟用中的欄位，不能是公式、彙總、自動編號、狀態、轉換追溯、流水帳沖銷或鎖定帶值的欄位";

    // ── 入口約束（§5.2、§9.2、§9.3） ──
    public static string EntryMismatch(string s) => MessageText.Get(null, MessageText.ApprovalEntryMismatch, s);
    public static string NoFlow(string s) => MessageText.Get(null, MessageText.ApprovalNoFlow, s);
    public static string DirectNeedsActive(string s) => MessageText.Get(null, MessageText.ApprovalDirectNeedsActive, s);
    public static string LockEntry(string from, string to) => MessageText.Get(null, MessageText.ApprovalLockEntry, from, to);
    public const string InitialLocked = "起始狀態不能是簽核鎖定狀態";
    public static string LockedMarkedEditable(string s) => MessageText.Get(null, MessageText.ApprovalLockedMarkedEditable, s);
    public static string RejectToInvalid(string flow, string from, string rt) => MessageText.Get(null, MessageText.ApprovalRejectToInvalid, flow, from, rt);
    public static string RejectToLocked(string flow) => MessageText.Get(null, MessageText.ApprovalRejectToLocked, flow);
    public static string EditableFromLocked(string flow) => MessageText.Get(null, MessageText.ApprovalEditableFromLocked, flow);
    public static string EditableInClosure(string field, string via, string flow) => MessageText.Get(null, MessageText.ApprovalEditableInClosure, field, via, flow);
    public static string ViaCondition => MessageText.Get(null, MessageText.ApprovalViaCondition);
    public static string EventPushes(string ev, string s) => MessageText.Get(null, MessageText.ApprovalEventPushes, ev, s);

    // ── 簽核人解析（§6.5） ──
    // 以下到「送出與動作」都是一般使用者執行期會看到的訊息：回 MessageRef（鍵在 MessageText），到 WebAPI 才依請求語系解析。
    // 關卡、來源名稱等參數可直接傳 I18nText（會依語系挑文字）或字串。
    public static MessageRef TooManyApprovers(object stage, int max) => MessageRef.Of(MessageText.ApprovalTooManyApprovers, stage, max);
    public static MessageRef FlowConditionUndecidable(object flow) => MessageRef.Of(MessageText.ApprovalFlowUndecidable, flow);
    public static MessageRef NoApprover(object stage, object source) => MessageRef.Of(MessageText.ApprovalNoApprover, stage, source);
    /// <summary>備援說明會寫進簽核歷程（資料庫），固定繁中，不隨請求語系。</summary>
    public static string FallbackNote(string source) => $"來源 {source} 找不到簽核人，依設定改派備援簽核人";
    /// <summary>重新比對的歷程說明（設計 §5.5 第 4 到 6 點），同樣固定繁中。</summary>
    public static string RerouteNote(string flow) => $"單據內容已變，改用流程「{flow}」重新簽核";
    public const string RerouteFallbackNote = "單據內容已變，沒有符合的流程，改由備援簽核人重新簽核";
    public static string ReroutePickNote(string flow) => $"單據內容已變，改用流程「{flow}」，需由發起人重新送出";
    // 以下 I18nText 標籤對每個已安裝語系各產生一句（語系包 i4c 計畫判斷 2、8）：每次呼叫依當下的語系快照，不在型別初始化時算一次
    public static I18nText FallbackStageName(IMessageCatalog m) => m.AsI18n(MessageText.ApprovalFallbackStage);
    public static string ManagerLabel(int level) => MessageText.Get(null, MessageText.ApprovalManagerLabel, level);
    public static I18nText ManagerLabelI18n(IMessageCatalog m, int level) => m.AsI18n(MessageText.ApprovalManagerLabel, level);
    public static readonly string PickLabel = MessageText.Get(null, MessageText.ApprovalPickLabel);
    public static I18nText PickLabelI18n(IMessageCatalog m) => m.AsI18n(MessageText.ApprovalPickLabel);

    // ── 設計器的進行中實例守衛（§8.6，管理類，不在執行期語系化範圍） ──
    private static string Listing(IReadOnlyList<string> titles, int total) =>
        string.Concat(titles.Select(t => $"「{t}」")) + (total > titles.Count ? $"等 {total} 筆" : "");
    public static string DefinitionBlockedByPending(IReadOnlyList<string> titles, int total) =>
        $"{Listing(titles, total)}正在簽核中，這項修改會改變簽核中單據的內容（欄位值與異動歷程），請等簽核結束或撤回後再改";
    public static string WorkflowBlockedByPending(IReadOnlyList<string> titles, int total) =>
        $"{Listing(titles, total)}正在簽核中，這項修改會拆掉它們要走的轉移或狀態，請等簽核結束或撤回後再改";

    // ── 設計器的鎖定資料守衛（§8.6，管理類，不在執行期語系化範圍） ──
    public static string UnlockBlockedByRecords(int count) =>
        $"有 {count} 筆記錄停在會被解除鎖定的狀態；請先把它們轉回可編輯的狀態，或保留需簽核設定";
    public static string PurgeBlockedByLocked(string fieldLabel, int count) =>
        $"有 {count} 筆停在簽核鎖定狀態的記錄在「{fieldLabel}」有值，刪除欄位會清掉這些值；請先把它們轉回可編輯的狀態";

    public static string FillTargetEditable(string fieldLabel) =>
        $"鎖定帶值不能指向簽核人可編輯的欄位「{fieldLabel}」；請改成預設帶值，或先從流程的可編輯欄位拿掉";

    // ── 簽核中的寫入（§5.3、§8.5） ──
    public static readonly MessageRef NeedsSubmit = MessageRef.Of(MessageText.ApprovalNeedsSubmit);
    public static readonly MessageRef Pending = MessageRef.Of(MessageText.ApprovalPending);
    public static readonly MessageRef WithdrawFirst = MessageRef.Of(MessageText.ApprovalWithdrawFirst);
    public static MessageRef EventBlocked(long id) => MessageRef.Of(MessageText.ApprovalEventBlocked, id);
    public static MessageRef TransitionBlocked(long id) => MessageRef.Of(MessageText.ApprovalTransitionBlocked, id);
    /// <summary>鎖定狀態的記錄被改到鎖定欄位（§8.5、§9.3）；fieldLabel 可傳 I18nText 或字串。</summary>
    public static MessageRef FieldLocked(object fieldLabel) => MessageRef.Of(MessageText.ApprovalFieldLocked, fieldLabel);

    /// <summary>鎖定狀態的記錄不能再上傳附件（§8.5、§9.3）。</summary>
    public static readonly MessageRef AttachmentLocked = MessageRef.Of(MessageText.AttachmentLocked);

    // ── 送出與動作（§5.2、§7） ──
    public static readonly MessageRef NotApprovalTransition = MessageRef.Of(MessageText.ApprovalNotApprovalTransition);
    public static readonly MessageRef AlreadyPending = MessageRef.Of(MessageText.ApprovalAlreadyPending);
    public static readonly MessageRef NoMatchingFlow = MessageRef.Of(MessageText.ApprovalNoMatchingFlow);
    public static readonly MessageRef PickInvalid = MessageRef.Of(MessageText.ApprovalPickInvalid);
    public static readonly MessageRef PickCandidatesUnmatched = MessageRef.Of(MessageText.ApprovalPickCandidatesUnmatched);
    public static MessageRef PickCount(int min, int max) =>
        min == max ? MessageRef.Of(MessageText.ApprovalPickExact, min) : MessageRef.Of(MessageText.ApprovalPickCount, min, max);
    public static readonly MessageRef UserFieldNotCandidate = MessageRef.Of(MessageText.ApprovalUserFieldNotCandidate);
    public static readonly MessageRef UserFieldIsInitiator = MessageRef.Of(MessageText.ApprovalUserFieldIsInitiator);
    public static readonly MessageRef CommentRequired = MessageRef.Of(MessageText.ApprovalCommentRequired);
    public static MessageRef CommentTooLong(int max) => MessageRef.Of(MessageText.ApprovalCommentTooLong, max);
    public static readonly MessageRef TaskNotFound = MessageRef.Of(MessageText.ApprovalTaskNotFound);
    public static readonly MessageRef StageHandled = MessageRef.Of(MessageText.ApprovalStageHandled);
    public static readonly MessageRef StateChanged = MessageRef.Of(MessageText.ApprovalStateChanged);
    public static readonly MessageRef CannotWithdraw = MessageRef.Of(MessageText.ApprovalCannotWithdraw);
    public static readonly MessageRef NoPreviousStage = MessageRef.Of(MessageText.ApprovalNoPreviousStage);
    public static readonly MessageRef NotEditableField = MessageRef.Of(MessageText.ApprovalNotEditableField);
    public static readonly MessageRef FieldHiddenForApprover = MessageRef.Of(MessageText.ApprovalFieldHiddenForApprover);
    public static readonly MessageRef FieldReadOnlyForApprover = MessageRef.Of(MessageText.ApprovalFieldReadOnlyForApprover);
    public static readonly MessageRef RejectTargetInvalid = MessageRef.Of(MessageText.ApprovalRejectTargetInvalid);
    public static readonly MessageRef TargetInactive = MessageRef.Of(MessageText.ApprovalTargetInactive);
    public static readonly MessageRef TargetSelf = MessageRef.Of(MessageText.ApprovalTargetSelf);
    public static readonly MessageRef TargetInitiator = MessageRef.Of(MessageText.ApprovalTargetInitiator);
    public static readonly MessageRef TargetInStage = MessageRef.Of(MessageText.ApprovalTargetInStage);
    public static I18nText AddSignStageName(IMessageCatalog m) => m.AsI18n(MessageText.ApprovalAddSignStage);
    public static readonly MessageRef AddSignUsersRequired = MessageRef.Of(MessageText.ApprovalAddSignUsersRequired);
    public static MessageRef AddSignTooManyUsers(int max) => MessageRef.Of(MessageText.ApprovalAddSignTooManyUsers, max);
    public static MessageRef AddSignLimit(int max) => MessageRef.Of(MessageText.ApprovalAddSignLimit, max);
    public static readonly MessageRef AddSignModeInvalid = MessageRef.Of(MessageText.ApprovalAddSignModeInvalid);
    public static readonly MessageRef DelegateSelf = MessageRef.Of(MessageText.ApprovalDelegateSelf);
    public static readonly MessageRef DelegateInactive = MessageRef.Of(MessageText.ApprovalDelegateInactive);
    public static readonly MessageRef DelegatePeriod = MessageRef.Of(MessageText.ApprovalDelegatePeriod);
    public static readonly MessageRef DelegateEnded = MessageRef.Of(MessageText.ApprovalDelegateEnded);
    public static readonly MessageRef RuntimeInvalid = MessageRef.Of(MessageText.ApprovalRuntimeInvalid);
    /// <summary>graph 實例的結構再驗不過（送出、同意、加簽、退回上一關）：回 409 並登記異常通知，所以文字說已通知（計畫 fg2 J7、U11）。</summary>
    public static readonly MessageRef GraphRuntimeInvalid = MessageRef.Of(MessageText.ApprovalGraphRuntimeInvalid);
    /// <summary>預覽與設計器試算遇到結構不合法的流程圖：預覽不寫入、不通知，所以只請發起人聯絡管理員（U12）。</summary>
    public static MessageRef GraphPreviewInvalid(object flow) => MessageRef.Of(MessageText.ApprovalGraphPreviewInvalid, flow);
    /// <summary>條件節點的出線無法判斷（引用的欄位或選項已不在）：409 並登記異常通知，不走預設線（流程圖設計 §8.8；J8）。name 是節點名稱（I18nText）或代號。</summary>
    public static MessageRef ConditionNodeUndecidable(object name) => MessageRef.Of(MessageText.ApprovalConditionNodeUndecidable, name);
    /// <summary>graph 處理權在重試次數內拿不到（同一張單同時有太多人動作；流程圖設計 §8.13、J16）。</summary>
    public static readonly MessageRef Busy = MessageRef.Of(MessageText.ApprovalBusy);
    /// <summary>graph 實例層動作（撤回、終止）帶的版本已過期，而單據仍在簽核中：請重新整理（U13 ③）。</summary>
    public static readonly MessageRef InstanceChanged = MessageRef.Of(MessageText.ApprovalInstanceChanged);
    /// <summary>graph 晚到動作：自己的任務因任一到齊被取消（U13 ②）。</summary>
    public static readonly MessageRef BranchCompleted = MessageRef.Of(MessageText.ApprovalBranchCompleted);
    /// <summary>graph 晚到動作：單據已被退回（U13 ①）。</summary>
    public static readonly MessageRef InstanceReturned = MessageRef.Of(MessageText.ApprovalInstanceReturned);
    /// <summary>任一到齊通過、取消其他分支的歷程 comment：固定繁中、只給資料庫與稽核；畫面依 DataJson 組字（U8）。</summary>
    public static string BranchCancelledNote(string name) => $"分支「{name}」已完成，其他分支自動取消";
    // 通知節點的歷程 comment（流程圖設計 §12.4）：同 BranchCancelledNote，固定繁中、只給資料庫與稽核；畫面依 DataJson 的 count／total／truncated／none 組字
    public static string NotifyNote(int count) => $"已通知 {count} 人";
    public const string NotifyNoneNote = "沒有收件人，未發送";
    public static string NotifyTruncatedNote(int sent, int total) => $"收件人 {total} 人超過上限，只通知前 {sent} 人";
    public static readonly MessageRef RecordGone = MessageRef.Of(MessageText.ApprovalRecordGone);
    public static readonly MessageRef NoWorkflow = MessageRef.Of(MessageText.ApprovalNoWorkflow);
    public static readonly MessageRef FlowVersionMissing = MessageRef.Of(MessageText.ApprovalFlowVersionMissing);
    public static readonly MessageRef StageDefMissing = MessageRef.Of(MessageText.ApprovalStageDefMissing);
    public static readonly MessageRef BoxInvalid = MessageRef.Of(MessageText.ApprovalBoxInvalid);
    public static readonly MessageRef StatusInvalid = MessageRef.Of(MessageText.ApprovalStatusInvalid);

    // 設計器的定義驗證訊息
    public const string EditableFieldHidden = "可編輯欄位不能是對這一關簽核人（或備援）所屬群組隱藏或限定可見的欄位";
}

