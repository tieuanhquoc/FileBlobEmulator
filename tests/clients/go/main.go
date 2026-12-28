package main

import (
	"bytes"
	"context"
	"crypto/rand"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"os"
	"strings"
	"time"

	"github.com/Azure/azure-sdk-for-go/sdk/azcore/to"
	"github.com/Azure/azure-sdk-for-go/sdk/data/aztables"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azblob"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azblob/bloberror"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azblob/container"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azblob/sas"
	datalake "github.com/Azure/azure-sdk-for-go/sdk/storage/azdatalake/directory"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azdatalake/filesystem"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azfile/directory"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azfile/share"
	"github.com/Azure/azure-sdk-for-go/sdk/storage/azqueue"
)

var ctx = context.Background()

func must[T any](value T, err error) T {
	if err != nil {
		fmt.Fprintln(os.Stderr, err)
		os.Exit(1)
	}
	return value
}

func check(what string, isRight bool) {
	if !isRight {
		fmt.Fprintln(os.Stderr, "WRONG:", what)
		os.Exit(1)
	}
	fmt.Println("  ok", what)
}

func read(client *container.Client, name string) []byte {
	answer := must(client.NewBlobClient(name).DownloadStream(ctx, nil))
	defer answer.Body.Close()
	return must(io.ReadAll(answer.Body))
}

func list(client *container.Client, prefix string) []string {
	var names []string
	for pages := client.NewListBlobsFlatPager(&container.ListBlobsFlatOptions{Prefix: &prefix}); pages.More(); {
		for _, item := range must(pages.NextPage(ctx)).Segment.BlobItems {
			names = append(names, *item.Name)
		}
	}
	return names
}

func main() {
	connection := os.Getenv("STORAGE_CONNECTION")
	random := make([]byte, 4)
	must(rand.Read(random))
	run := hex.EncodeToString(random)

	service := must(azblob.NewClientFromConnectionString(connection, nil))
	name := "go-" + run
	must(service.CreateContainer(ctx, name, nil))
	files := service.ServiceClient().NewContainerClient(name)
	path := "thư mục/Hóa đơn #1 100%.txt"
	must(service.UploadBuffer(ctx, name, path, []byte("xin chào"), &azblob.UploadBufferOptions{Metadata: map[string]*string{"CreatedBy": to.Ptr("go")}}))
	check("blob content", string(read(files, path)) == "xin chào")
	properties := must(files.NewBlobClient(path).GetProperties(ctx, nil))
	saved := ""
	for key, value := range properties.Metadata {
		if strings.EqualFold(key, "CreatedBy") {
			saved = *value
		}
	}
	check("metadata", saved == "go")
	names := list(files, "thư mục/")
	check("list by prefix", len(names) == 1 && names[0] == path)

	large := make([]byte, 20<<20+7)
	must(rand.Read(large))
	must(service.UploadBuffer(ctx, name, "large.bin", large, &azblob.UploadBufferOptions{BlockSize: 4 << 20, Concurrency: 4}))
	check("20 MB in blocks", bytes.Equal(read(files, "large.bin"), large))

	link := must(files.NewBlobClient(path).GetSASURL(sas.BlobPermissions{Read: true}, time.Now().Add(time.Hour), nil))
	answer := must(http.Get(link))
	check("SAS link reads", string(must(io.ReadAll(answer.Body))) == "xin chào")
	refused := must(http.DefaultClient.Do(must(http.NewRequest(http.MethodDelete, link, nil))))
	check("SAS link cannot delete", refused.StatusCode == http.StatusForbidden)
	must(service.DeleteContainer(ctx, name, nil))

	queue := must(azqueue.NewQueueClientFromConnectionString(connection, name, nil))
	must(queue.Create(ctx, nil))
	// This SDK sends the text as it is, so a text with < has to be encoded by the caller.
	must(queue.EnqueueMessage(ctx, "tin nhắn 1", nil))
	message := must(queue.DequeueMessage(ctx, nil)).Messages[0]
	check("queue message", *message.MessageText == "tin nhắn 1")
	must(queue.DeleteMessage(ctx, *message.MessageID, *message.PopReceipt, nil))
	check("queue is empty", *must(queue.GetProperties(ctx, nil)).ApproximateMessagesCount == 0)
	must(queue.Delete(ctx, nil))

	table := must(aztables.NewServiceClientFromConnectionString(connection, nil)).NewClient("go" + run)
	must(table.CreateTable(ctx, nil))
	entity := aztables.EDMEntity{
		Entity:     aztables.Entity{PartitionKey: "VN", RowKey: "it's 1"},
		Properties: map[string]any{"Total": 3.5, "Big": aztables.EDMInt64(9007199254740993), "Paid": true},
	}
	must(table.UpsertEntity(ctx, must(json.Marshal(entity)), nil))
	filter := "PartitionKey eq 'VN' and Big gt 9007199254740992L"
	found := must(table.NewListEntitiesPager(&aztables.ListEntitiesOptions{Filter: &filter}).NextPage(ctx)).Entities
	check("table query", len(found) == 1)
	var back aztables.EDMEntity
	must(0, json.Unmarshal(found[0], &back))
	check("table types", back.Properties["Total"] == 3.5 && back.Properties["Big"] == aztables.EDMInt64(9007199254740993) && back.Properties["Paid"] == true)
	must(table.Delete(ctx, nil))

	// Behind a gateway that goes by the path, file shares have a connection string of their own.
	fileConnection := os.Getenv("STORAGE_FILE_CONNECTION")
	if fileConnection == "" {
		fileConnection = connection
	}
	checkShare(fileConnection, name, large)
	checkLake(connection, service, name, large)

	if _, err := service.CreateContainer(ctx, "clients-shared", nil); err != nil && !bloberror.HasCode(err, bloberror.ContainerAlreadyExists) {
		must(0, err)
	}
	must(service.UploadBuffer(ctx, "clients-shared", "from-go.txt", []byte("go: xin chào"), nil))
	shared := service.ServiceClient().NewContainerClient("clients-shared")
	var writers []string
	for _, name := range list(shared, "") {
		writer := strings.TrimSuffix(strings.TrimPrefix(name, "from-"), ".txt")
		if string(read(shared, name)) != writer+": xin chào" {
			must(0, fmt.Errorf("WRONG: %s", name))
		}
		writers = append(writers, writer)
	}
	fmt.Println("  ok reads what was written by", strings.Join(writers, ", "))
}

func checkShare(connection, name string, large []byte) {
	files := must(share.NewClientFromConnectionString(connection, name, nil))
	must(files.Create(ctx, nil))
	folder := files.NewDirectoryClient("thư mục")
	must(folder.Create(ctx, nil))
	file := folder.NewFileClient("Hóa đơn #1 100%.txt")
	must(file.Create(ctx, int64(len(large)), nil))
	must(0, file.UploadBuffer(ctx, large, nil))
	back := make([]byte, len(large))
	must(file.DownloadBuffer(ctx, back, nil))
	check("20 MB in a file share", bytes.Equal(back, large))
	must(file.Rename(ctx, "moved.txt", nil))
	page := must(files.NewRootDirectoryClient().NewListFilesAndDirectoriesPager(&directory.ListFilesAndDirectoriesOptions{}).NextPage(ctx)).Segment
	check("file share is listed after a rename", len(page.Files) == 1 && *page.Files[0].Name == "moved.txt" && len(page.Directories) == 1)
	must(files.Delete(ctx, nil))
}

func checkLake(connection string, service *azblob.Client, name string, large []byte) {
	name = strings.Replace(name, "go-", "go-lake-", 1)
	lake := must(filesystem.NewClientFromConnectionString(connection, name, nil))
	must(lake.Create(ctx, nil))
	report := lake.NewFileClient("thư mục/Hóa đơn #1 100%.txt")
	must(report.Create(ctx, nil))
	must(0, report.UploadBuffer(ctx, large, nil))
	must(lake.NewDirectoryClient("thư mục").Rename(ctx, "moved", &datalake.RenameOptions{}))
	var paths []string
	for _, item := range must(lake.NewListPathsPager(true, nil).NextPage(ctx)).Paths {
		paths = append(paths, *item.Name)
	}
	check("Data Lake directory is renamed", strings.Join(paths, ",") == "moved,moved/Hóa đơn #1 100%.txt")
	check("Data Lake file is a blob", bytes.Equal(read(service.ServiceClient().NewContainerClient(name), paths[1]), large))
	must(lake.Delete(ctx, nil))
}
