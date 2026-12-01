/** 掃原始碼的守衛測試比對路徑前先換成 '/'：allowlist 與例外清單用 '/' 寫，Windows 的 path 函式產生 '\\'（#189）。 */
export const toPosixPath = (p: string) => p.replaceAll('\\', '/');
