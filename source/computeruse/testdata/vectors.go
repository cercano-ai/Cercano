// Package vectors embeds reviewed, shared cross-language test data, not authority.
package vectors

import "embed"

//go:embed fingerprint-vectors.json identity.json observation-vectors.json readiness-vectors.json
var Files embed.FS
