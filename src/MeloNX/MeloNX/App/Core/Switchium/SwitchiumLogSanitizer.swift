//
//  SwitchiumLogSanitizer.swift
//  Switchium-iOS (AGPL-3.0)
//
//  Redacts cryptographic keys, tokens, and local desktop user paths before
//  exporting diagnostic logs so exported files contain zero secrets.
//

import Foundation

public enum SwitchiumLogSanitizer {
    private struct Rule {
        let regex: NSRegularExpression
        let replacement: String
    }

    private static let rules: [Rule] = {
        let specs: [(String, String)] = [
            // Switch key material lines (prod.keys / title.keys style key=hex)
            (
                "(?im)^(\\s*(?:master_key|master_kek|header_key|key_area_key|titlekek|package[12]_key|tsec_|bis_key|sd_card_|aes_kek_|aes_key_|eticket_rsa_|keyblob|mariko_|ssl_rsa_|save_mac_)[a-z0-9_]*\\s*[=:]\\s*)[0-9a-fA-F\\s]{16,}$",
                "$1<REDACTED_KEY>"
            ),
            // Generic 32-char or 64-char hex secret assignments (keys/tickets/hashes after key/secret/token=)
            (
                "(?i)((?:key|secret|token|password|passwd|pairing|certificate|p12)[a-z0-9_\\-]*\\s*[=:]\\s*)[0-9a-fA-F]{32,}",
                "$1<REDACTED_HEX>"
            ),
            // GitHub / Bearer tokens
            (
                "(?i)(Bearer\\s+)[A-Za-z0-9._~+/\\-=]{12,}",
                "$1<REDACTED_TOKEN>"
            ),
            (
                "\\b(gh[pousr]_[A-Za-z0-9_]{16,}|github_pat_[A-Za-z0-9_]{20,})\\b",
                "<REDACTED_TOKEN>"
            ),
            // Standalone 64-hex-char strings (256-bit Switch header/XTS keys)
            (
                "(?<![0-9a-fA-F])[0-9a-fA-F]{64}(?![0-9a-fA-F])",
                "<REDACTED_64HEX>"
            ),
            // Windows / macOS host home paths
            (
                "(?i)([A-Z]:\\\\Users\\\\)[^\\\\\\s\"']+",
                "$1<REDACTED_USER>"
            ),
            (
                "(/Users/)[^/\\s\"']+",
                "$1<REDACTED_USER>"
            ),
        ]

        return specs.compactMap { pattern, replacement in
            guard let regex = try? NSRegularExpression(pattern: pattern, options: []) else {
                return nil
            }
            return Rule(regex: regex, replacement: replacement)
        }
    }()

    public static func sanitize(_ raw: String) -> String {
        var result = raw
        for rule in rules {
            let range = NSRange(location: 0, length: (result as NSString).length)
            result = rule.regex.stringByReplacingMatches(in: result, options: [], range: range, withTemplate: rule.replacement)
        }
        return result
    }

    public static func sanitizeLines(_ lines: [String]) -> [String] {
        lines.map { sanitize($0) }
    }
}
