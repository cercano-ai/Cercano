// identitycheck is an offline consumer, not a broker client or authenticator.
package main

import (
	"cercano/source/computeruse/internal/selfcheck"
	"fmt"
	"log"
)

func main() {
	if err := selfcheck.Run(); err != nil {
		log.Fatal(err)
	}
	fmt.Println("Go shared fingerprint/identity/wire/mismatch checks PASS (not authentication or attachment)")
}
