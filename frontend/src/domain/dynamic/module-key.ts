/** 模組代碼與任務規則 key 的格式（技術限制），與後端 CodeFormats.ModuleKey 相同；不合格式的送出一定被後端擋。 */
export const MODULE_KEY_RE = /^[a-z][a-z0-9-]{1,39}$/;
