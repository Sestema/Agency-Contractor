import { deepMerge, en, ru as packagedRu, type Translations } from '@docx-editor.dev/i18n';
import { uk } from './uk';
import { ru } from './ru';
import { cs } from './cs';

function fill(base: Translations, catalog: Translations): Translations {
  return deepMerge(base, catalog) as Translations;
}

export function catalogFor(languageCode: string): Translations {
  switch (languageCode) {
    case 'uk':
      return fill(en, uk);
    case 'cs':
      return fill(en, cs);
    case 'ru':
      return fill(packagedRu, ru);
    default:
      return en;
  }
}

export function regionalLocaleFor(languageCode: string): string {
  switch (languageCode) {
    case 'uk':
      return 'uk-UA';
    case 'ru':
      return 'ru-RU';
    case 'cs':
      return 'cs-CZ';
    default:
      return 'en-US';
  }
}
