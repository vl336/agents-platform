export function validateRepositoryUrl(rawUrl: string): string | null {
  const value = rawUrl.trim()
  if (!value) {
    return 'Укажите URL репозитория.'
  }
  if (value.length > 500) {
    return 'URL репозитория не должен превышать 500 символов.'
  }

  let parsed: URL
  try {
    parsed = new URL(value)
  } catch {
    return 'URL репозитория должен быть абсолютным http:// или https:// адресом.'
  }

  if (parsed.protocol !== 'http:' && parsed.protocol !== 'https:') {
    return 'URL репозитория должен начинаться с http:// или https://.'
  }

  if (parsed.username || parsed.password) {
    return 'URL репозитория не должен содержать встроенные учётные данные.'
  }

  return null
}

export function validateBranchName(rawBranch: string): string | null {
  const branch = rawBranch.trim()
  if (!branch) {
    return 'Укажите название ветки.'
  }
  if (branch.length > 200) {
    return 'Название ветки не должно превышать 200 символов.'
  }
  if (
    branch === '@' ||
    branch.startsWith('-') ||
    branch.startsWith('/') ||
    branch.endsWith('/') ||
    branch.endsWith('.') ||
    branch.includes('..') ||
    branch.includes('//') ||
    branch.includes('@{')
  ) {
    return `Ветка «${branch}» не соответствует правилам имён Git.`
  }

  for (let i = 0; i < branch.length; i++) {
    const code = branch.charCodeAt(i)
    const ch = branch[i]!
    if (
      code <= 0x1f ||
      code === 0x7f ||
      /\s/.test(ch) ||
      '~^:?*[\\'.includes(ch)
    ) {
      return `Ветка «${branch}» содержит недопустимые символы.`
    }
  }

  for (const segment of branch.split('/')) {
    if (!segment || segment.startsWith('.') || segment.endsWith('.lock')) {
      return `Ветка «${branch}» содержит недопустимый сегмент пути.`
    }
  }

  return null
}

export function sanitizeHttpUrl(rawUrl: string): string | null {
  try {
    const parsed = new URL(rawUrl.trim())
    if (parsed.protocol === 'http:' || parsed.protocol === 'https:') {
      return parsed.toString()
    }
    return null
  } catch {
    return null
  }
}
