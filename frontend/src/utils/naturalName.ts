const collator = new Intl.Collator("zh-CN", { numeric: true })
const numerals = /[零〇一二两兩三四五六七八九十百千万萬亿億]+/g
const units: Record<string, number> = { 十: 10, 百: 100, 千: 1000, 万: 10000, 萬: 10000, 亿: 100000000, 億: 100000000 }

// 与后端 NaturalName 保持一致。逐位写法保留前导零，带单位的写法按万、亿分段。
function decimal(text: string) {
  const digits = text.replace(/[零〇一二两兩三四五六七八九]/g, ch =>
    ch === "〇" ? "0" : ch === "两" || ch === "兩" ? "2" : String("零一二三四五六七八九".indexOf(ch)))
  if (/^\d+$/.test(digits)) return digits

  let total = 0, section = 0, digit = 0, lastSmall = 10000, lastLarge = Infinity
  for (const ch of digits) {
    const unit = units[ch]
    if (!unit) {
      if (digit) return text
      digit = Number(ch)
    } else if (unit < 10000) {
      if (unit >= lastSmall || (!digit && (unit !== 10 || section))) return text
      section += (digit || 1) * unit
      lastSmall = unit
      digit = 0
    } else {
      if (unit >= lastLarge || !(section + digit)) return text
      total += (section + digit) * unit
      lastLarge = unit
      lastSmall = 10000
      section = digit = 0
    }
  }
  return String(total + section + digit)
}

function nameKey(name: string) {
  return name.replace(numerals, (text, index) => {
    // 不把“三体”“一生”等普通词的开头当成序号。
    const after = name[index + text.length]
    if (after && name[index - 1] !== "第" && /\p{L}/u.test(after) &&
        !"章回集季期卷部篇话話节節册冊页頁幕讲講课課段曲首年日月号號".includes(after)) return text
    return decimal(text)
  })
}

export function compareNatural(a: string, b: string) {
  return collator.compare(nameKey(a), nameKey(b)) || (a < b ? -1 : a > b ? 1 : 0)
}
