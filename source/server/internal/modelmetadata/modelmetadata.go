package modelmetadata

// Vision represents the vision capability status of a model.
//
// VisionUnknown is deliberately the ZERO value. A zero Evidence — from a map
// miss, an unset struct field, or a decoded message with the field absent —
// must mean "no evidence", and callers compare against VisionUnknown to detect
// exactly that. Making unknown anything other than the zero value creates a
// fourth, nameless state that compares equal to none of the three and silently
// fails those checks.
type Vision int

const (
	VisionUnknown Vision = iota
	VisionSupported
	VisionUnsupported
)

// String renders the capability for logs and test failures.
func (v Vision) String() string {
	switch v {
	case VisionSupported:
		return "supported"
	case VisionUnsupported:
		return "unsupported"
	default:
		return "unknown"
	}
}

// Temperature records whether a model accepts an explicit sampling temperature.
//
// TemperatureUnknown is the ZERO value for the same reason VisionUnknown is:
// absent evidence must not read as a statement either way. An adapter sends a
// requested temperature for Unknown and Supported, and withholds it only for
// Unsupported.
type Temperature int

const (
	TemperatureUnknown Temperature = iota
	TemperatureSupported
	TemperatureUnsupported
)

// String renders the capability for logs and test failures.
func (t Temperature) String() string {
	switch t {
	case TemperatureSupported:
		return "supported"
	case TemperatureUnsupported:
		return "unsupported"
	default:
		return "unknown"
	}
}

// Identity represents a model's unique identifier without credentials
// Profile is the account profile that made this observation, representing
// credential-free account scope
type Identity struct {
	Profile  string
	Provider string
	BaseURL  string
	Route    string
	Model    string
}

// Evidence contains metadata about a model's capabilities
type Evidence struct {
	ContextWindow int
	Vision        Vision
	// Temperature is whether the model accepts an explicit temperature. Only
	// shipped evidence supplies it today. Provider adapters read
	// modelevidence.ShippedTemperature directly, so the host-to-worker
	// snapshot does not carry this field.
	Temperature Temperature
	// MaxOutputTokens is the model's provider-enforced maximum OUTPUT tokens —
	// an output-specific cap, never derived from the context window. Zero means
	// unknown. Only shipped evidence supplies it today; like Temperature, the
	// host-to-worker snapshot does not carry it — the worker recomputes it from
	// modelevidence.ShippedMaxOutputTokens for each entry's identity.
	MaxOutputTokens int
}

// Normalized ensures malformed or absent evidence cannot grant a capability.
func (e Evidence) Normalized() Evidence {
	if e.ContextWindow < 0 {
		e.ContextWindow = 0
	}
	if e.Vision != VisionSupported && e.Vision != VisionUnsupported {
		e.Vision = VisionUnknown
	}
	if e.Temperature != TemperatureSupported && e.Temperature != TemperatureUnsupported {
		e.Temperature = TemperatureUnknown
	}
	if e.MaxOutputTokens < 0 {
		e.MaxOutputTokens = 0
	}
	return e
}

// Entry combines Identity with Evidence
type Entry struct {
	Identity Identity
	Evidence Evidence
}

// Snapshot is a collection of model metadata entries
type Snapshot []Entry

// Lookup finds evidence for an exact identity match
func (s Snapshot) Lookup(identity Identity) (Evidence, bool) {
	for _, entry := range s {
		if entry.Identity == identity {
			return entry.Evidence.Normalized(), true
		}
	}
	return Evidence{}, false
}
