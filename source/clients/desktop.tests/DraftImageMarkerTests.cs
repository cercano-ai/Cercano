using Xunit;

namespace Cercano.Desktop.Tests;

public sealed class DraftImageMarkerTests
{
    private static SavedBlock Image(byte value) => new("", "image/png", [value]);

    [Fact]
    public void DetachedImageIsNotCarriedAcrossAnUpdate()
    {
        var vm = new WorkspaceViewModel();
        vm.Draft = vm.RegisterImages([Image(1), Image(2)])!;
        var (first, second) = (vm.Thumbnails[0], vm.Thumbnails[1]);
        vm.Draft = second.Marker;
        vm.DetachImage(first);
        // The same text typed back is not the removed image, now or after the restart.
        vm.Draft = first.Marker + second.Marker;
        Assert.Same(second, Assert.Single(vm.Thumbnails));

        var saved = vm.CaptureUpdateDrafts();
        Assert.Equal(2, Assert.Single(Assert.Single(saved).Images).Index);
        var restored = new WorkspaceViewModel();
        Assert.True(restored.ImportUpdateDrafts(saved));
        Assert.Equal("[image 1][image 2]", restored.Draft);
        Assert.Equal(2, Assert.Single(restored.Thumbnails).Index);
    }

    [Fact]
    public void ReferencedImageCannotBeDetached()
    {
        var vm = new WorkspaceViewModel();
        vm.Draft = vm.RegisterImages([Image(1)])!;
        var image = Assert.Single(vm.Thumbnails);
        vm.DetachImage(image);
        vm.Draft += " more";
        Assert.Same(image, Assert.Single(vm.Thumbnails));
    }

    [Fact]
    public void DetachingIsPerChat()
    {
        var vm = new WorkspaceViewModel();
        vm.Draft = vm.RegisterImages([Image(1)])!;
        var image = Assert.Single(vm.Thumbnails);
        vm.Selected = new("other", "Other", "", "");
        vm.DetachImage(image);
        vm.NewChat();
        vm.Draft += " more";
        Assert.Same(image, Assert.Single(vm.Thumbnails));
    }

    [Fact]
    public void RemovedImagesDoNotUseUpTheImageCount()
    {
        var vm = new WorkspaceViewModel();
        var first = vm.Draft = vm.RegisterImages([Image(1)])!;
        for (var i = 0; i < 64; i++)
        {
            vm.Draft = "";
            vm.Draft = vm.RegisterImages([Image(2)])!;
            Assert.Single(vm.Thumbnails);
        }
        // The history stays bounded: the oldest removed image is gone, a recent one is not.
        vm.Draft = first;
        Assert.Empty(vm.Thumbnails);
        vm.Draft = "[image 64]";
        Assert.Single(vm.Thumbnails);
    }

    [Fact]
    public void RemovedImagesMakeRoomLeastRecentlyRemovedFirst()
    {
        static SavedBlock Large() => new("", "image/png", new byte[12 << 20]);
        var vm = new WorkspaceViewModel();
        vm.Draft = vm.RegisterImages([Large(), Large()])!;
        vm.Draft = "[image 1]";
        vm.Draft = "";
        vm.Draft = vm.RegisterImages([Large()])!;
        // Image 2 was removed first, so it made room and image 1 can still come back.
        vm.Draft = "[image 1][image 2][image 3]";
        Assert.Equal([1, 3], vm.Thumbnails.Select(i => i.Index));
    }

    [Fact]
    public void AttachedImagesStillHitTheLimitsAndARefusalDropsNothing()
    {
        var vm = new WorkspaceViewModel();
        var all = vm.Draft = vm.RegisterImages(Enumerable.Repeat(Image(1), 64).ToArray())!;
        Assert.Null(vm.RegisterImages([Image(2)]));
        Assert.Equal(64, vm.Thumbnails.Count);
        // Repeated markers count against what can be sent.
        vm.Draft = all + "[image 1]";
        Assert.StartsWith("Remove repeated", vm.Status);

        vm = new();
        vm.Draft = vm.RegisterImages([new("", "image/png", new byte[20 << 20]), Image(1)])!;
        vm.Draft = "[image 1]";
        Assert.Null(vm.RegisterImages([new("", "image/png", new byte[13 << 20])]));
        vm.Draft = "[image 1][image 2]";
        Assert.Equal(2, vm.Thumbnails.Count);
    }

    [Fact]
    public void MakingRoomLeavesOtherChatsAlone()
    {
        static SavedBlock Large() => new("", "image/png", new byte[20 << 20]);
        var vm = new WorkspaceViewModel();
        vm.Draft = vm.RegisterImages([Large()])!;
        vm.Draft = "";
        vm.Selected = new("other", "Other", "", "");
        vm.Draft = vm.RegisterImages([Large()])!;
        vm.NewChat();
        vm.Draft = "[image 1]";
        Assert.Equal(1, Assert.Single(vm.Thumbnails).Index);
    }
}
