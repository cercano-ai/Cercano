//go:build !darwin

package googleworkspace

import "os"

func packagedOwned(os.FileInfo, bool) bool { return false }
func packagedFile(os.FileInfo) bool        { return false }
func packagedRoot(string, bool) bool       { return false }

func packagedPathACL(string, os.FileInfo) bool { return false }
