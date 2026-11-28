// Package sources owns the explicit complete development proto source closure.
package sources

import "embed"

const Broker = "cercano/computeruse/development/broker.proto"

// This schema has no imports; no external/WKT sources are omitted.
//
//go:embed cercano/computeruse/development/broker.proto
var Files embed.FS
