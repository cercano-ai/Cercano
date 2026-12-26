package config

import "testing"

func TestValidateRoutingLocalMember(t *testing.T) {
	c := routingFixture()
	c.ActiveCloudProfile = ProfileNameLocal
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
	c = routingFixture()
	c.SetPrimaryBackups([]string{"pb", ProfileNameLocal})
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
	c = routingFixture()
	c.SecondaryCloudProfile = ProfileNameLocal
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
	c = routingFixture()
	c.SecondaryBackupCloudProfile = ProfileNameLocal
	if err := c.ValidateRouting(); err != nil {
		t.Fatal(err)
	}
}

func TestValidateRoutingRejectsLocalDuplicatesAndUnknown(t *testing.T) {
	c := routingFixture()
	c.SetPrimaryBackups([]string{ProfileNameLocal, ProfileNameLocal})
	if err := c.ValidateRouting(); err == nil {
		t.Fatal("accepted duplicate local primary backups")
	}
	c = routingFixture()
	c.ActiveCloudProfile = ProfileNameLocal
	c.SetPrimaryBackups([]string{ProfileNameLocal})
	if err := c.ValidateRouting(); err == nil {
		t.Fatal("accepted local preferred + local backup")
	}
	c = routingFixture()
	c.ActiveCloudProfile = "missing"
	if err := c.ValidateRouting(); err == nil {
		t.Fatal("accepted unknown profile name")
	}
}

func TestValidCloudProfileNameRejectsLocal(t *testing.T) {
	if err := ValidCloudProfileName(ProfileNameLocal); err == nil {
		t.Fatal("accepted reserved name")
	}
	if err := ValidCloudProfileName("work"); err != nil {
		t.Fatal(err)
	}
}
