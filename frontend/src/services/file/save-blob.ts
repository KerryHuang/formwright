/** 把 Blob 存成使用者端的下載檔。 */
export function saveBlob(blob: Blob, name: string): void {
  const url = URL.createObjectURL(blob);
  const a = document.createElement('a');
  a.href = url;
  a.download = name;
  a.click();
  // 立刻 revoke 可能讓瀏覽器還沒開始下載就失效，延後釋放
  setTimeout(() => URL.revokeObjectURL(url), 1000);
}
