import type { ThemeBrand } from 'src/domain/theme/theme-model';
import { http } from 'src/services/api/http';

export type LogoVariant = 'light' | 'dark';

/** 公開的 Logo 端點（未登入也能讀）；v 隨 Logo 改變，換圖後不會拿到瀏覽器快取的舊圖。 */
export const brandLogoUrl = (variant: LogoVariant, brand: ThemeBrand): string =>
  `${http.defaults.baseURL}/brand/logo?variant=${variant}&v=${encodeURIComponent(brand.version)}`;
