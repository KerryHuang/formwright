import { computed } from 'vue';
import { useEffectivePolicies } from 'src/application/dynamic/queries/policies-queries';

/**
 * 報表與卡片「前 N 名」的 N 上限：政策 report.maxTopN 的生效值（單一來源，後端存檔時照它擋）。
 * 政策還沒讀到時回 undefined，輸入框不設上限，由後端回 400。
 */
export function useMaxTopN() {
  const policies = useEffectivePolicies(null);
  return computed<number | undefined>(() => {
    const v = policies.data.value?.values['report.maxTopN'];
    return typeof v === 'number' ? v : undefined;
  });
}

/** 列結構報表的列數上限：政策 report.maxStatementLines 的生效值（單一來源，後端存檔時照它擋）；還沒讀到時回 null。 */
export function useMaxStatementLines() {
  const policies = useEffectivePolicies(null);
  return computed<number | null>(() => {
    const v = policies.data.value?.values['report.maxStatementLines'];
    return typeof v === 'number' ? v : null;
  });
}
