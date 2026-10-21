package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"log"
	"math"
	"sync"
	"time"

	amqp "github.com/rabbitmq/amqp091-go"
)

const (
	amqpURL      = "amqp://admin:admin@127.0.0.1:5672/"
	exchangeName = "amq.direct"
	routingKey   = "Audit.LT.CGate"
	queueName    = "Audit_LT"
	
	threadCount  = 20  // ThreadCount
	totalCount   = 100 // InvocationCount на один поток (Всего 2000)
	batchSize    = 500 // Размер одной пачки для оптимизированного теста
)

type AuditLogMessage struct {
	AuditEnable string    `json:"AuditEnable"`
	ObjectId    *int      `json:"ObjectId"`
	KeyField    string    `json:"KeyField"`
	KeyValue    int64     `json:"KeyValue"`
	MessageCode string    `json:"MessageCode"`
	Message     string    `json:"Message"`
	DateCreate  string    `json:"DateCreate"`
	SysDbName   string    `json:"SysDbName"`
	SysUserName string    `json:"SysUserName"`
	SysHostName string    `json:"SysHostName"`
	SysAppName  string    `json:"SysAppName"`
}

func main() {
	conn, err := amqp.Dial(amqpURL)
	if err != nil {
		log.Fatalf("Не удалось подключиться к RabbitMQ: %v", err)
	}
	defer conn.Close()

	// Очищаем очереди перед тестами, чтобы замеры были честными
	purgeQueue(conn)

	// =======================================================================
	// ПРОГОН 1: СТАНДАРТНАЯ ОТПРАВКА (ПО ОДНОМУ СООБЩЕНИЮ)
	// =======================================================================
	fmt.Println("Запуск Теста 1: Стандартная отправка (по 1 сообщению)...")
	runStandardTest(conn)

	time.Sleep(1 * time.Second) // Пауза для стабилизации сети перед вторым тестом
	purgeQueue(conn)

	// =======================================================================
	// ПРОГОН 2: МАКСИМАЛЬНО ОПТИМИЗИРОВАННАЯ ОТПРАВКА (БАТЧИНГ В RAM)
	// =======================================================================
	fmt.Println("\nЗапуск Теста 2: Оптимизированная отправка (Батчинг пачками)...")
	runBatchedTest(conn)
}

// --- ТЕСТ 1: СТАНДАРТНЫЙ ВАРИАНТ ---
func runStandardTest(conn *amqp.Connection) {
	allDurations := make([]time.Duration, 0, threadCount*totalCount)
	var mu sync.Mutex
	var wg sync.WaitGroup
	
	nowStr := time.Now().UTC().Format(time.RFC3339)
	globalStart := time.Now()

	for t := 0; t < threadCount; t++ {
		wg.Add(1)
		go func(threadID int) {
			defer wg.Done()
			ch, _ := conn.Channel()
			defer ch.Close()

			localDurations := make([]time.Duration, totalCount)

			for i := 0; i < totalCount; i++ {
				logMsg := AuditLogMessage{
					AuditEnable: "FullAuditEnabled", KeyValue: int64(1000 + i),
					KeyField: fmt.Sprintf("Th_%d", threadID), Message: "Go Standard Payload",
					DateCreate: nowStr, SysDbName: "AudiTestDB", SysUserName: "sa",
				}
				body, _ := json.Marshal(logMsg)
				ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)

				opStart := time.Now()
				_ = ch.PublishWithContext(ctx, exchangeName, routingKey, false, false,
					amqp.Publishing{ContentType: "application/json", DeliveryMode: amqp.Transient, Body: body})
				opDuration := time.Since(opStart)
				cancel()

				localDurations[i] = opDuration
			}
			mu.Lock()
			allDurations = append(allDurations, localDurations...)
			mu.Unlock()
		}(t)
	}
	wg.Wait()
	printMetrics("СТАНДАРТНАЯ ОТПРАВКА (ПО 1 MSG)", time.Since(globalStart), allDurations)
}

// --- ТЕСТ 2: ОПТИМИЗИРОВАННЫЙ ВАРИАНТ (БАТЧИНГ) ---
func runBatchedTest(conn *amqp.Connection) {
	// Создаем потокобезопасный Go-канал в памяти для мгновенного сбора логов от всех потоков
	msgBuffer := make(chan []byte, threadCount*totalCount)
	
	var wgWorkers sync.WaitGroup
	var wgFlusher sync.WaitGroup

	nowStr := time.Now().UTC().Format(time.RFC3339)
	globalStart := time.Now()

	// 1. Включаем фоновый сборщик (Flusher). Он будет выгребать сообщения из памяти 
	// и упаковывать их в один массив байт (NDJSON / Массив), отправляя в RabbitMQ огромными пачками.
	wgFlusher.Add(1)
	go func() {
		defer wgFlusher.Done()
		ch, _ := conn.Channel()
		defer ch.Close()

		var batchBuffer bytes.Buffer
		currentBatchCount := 0

		for body := range msgBuffer {
			batchBuffer.Write(body)
			batchBuffer.WriteByte('\n') // Разделитель строк (удобно для Highload)
			currentBatchCount++

			// Если набрали пачку (например, 500 штук) или канал закрылся — стреляем в сеть
			if currentBatchCount >= batchSize {
				ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
				_ = ch.PublishWithContext(ctx, exchangeName, routingKey, false, false,
					amqp.Publishing{ContentType: "application/x-ndjson", DeliveryMode: amqp.Transient, Body: batchBuffer.Bytes()})
				cancel()
				
				batchBuffer.Reset()
				currentBatchCount = 0
			}
		}

		// Сбрасываем остатки, если они есть
		if currentBatchCount > 0 {
			ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
			_ = ch.PublishWithContext(ctx, exchangeName, routingKey, false, false,
				amqp.Publishing{ContentType: "application/x-ndjson", DeliveryMode: amqp.Transient, Body: batchBuffer.Bytes()})
			cancel()
		}
	}()

	// 2. Имитируем работу ваших 20 параллельных потоков бизнес-логики
	// Для них запись лога теперь — это мгновенный сброс в RAM-канал (`msgBuffer <-`)
	allDurations := make([]time.Duration, threadCount*totalCount)
	
	for t := 0; t < threadCount; t++ {
		wgWorkers.Add(1)
		go func(threadID int) {
			defer wgWorkers.Done()

			for i := 0; i < totalCount; i++ {
				logMsg := AuditLogMessage{
					AuditEnable: "FullAuditEnabled", KeyValue: int64(1000 + i),
					KeyField: fmt.Sprintf("Th_%d", threadID), Message: "Go Optimized Payload",
					DateCreate: nowStr, SysDbName: "AudiTestDB", SysUserName: "sa",
				}
				body, _ := json.Marshal(logMsg)

				// ---- Горячая точка замера бизнес-потока ----
				opStart := time.Now()
				
				msgBuffer <- body // Мгновенная Lock-Free передача в память
				
				opDuration := time.Since(opStart)
				// --------------------------------------------
				
				allDurations[threadID*totalCount+i] = opDuration
			}
		}(t)
	}

	wgWorkers.Wait()   // Ждем, пока потоки закончат генерировать логи
	close(msgBuffer)   // Сигнализируем флашеру, что данных больше не будет
	wgFlusher.Wait()   // Ждем, пока флашер вытолкнет последнюю пачку в RabbitMQ
	
	printMetrics("ОПТИМИЗИРОВАННЫЙ БАТЧИНГ (В RAM)", time.Since(globalStart), allDurations)
}

// --- СЛУЖЕБНЫЕ МЕТОДЫ ДЛЯ СТАТИСТИКИ ---
func printMetrics(testName string, wallTime time.Duration, durations []time.Duration) {
	var totalDuration time.Duration
	for _, d := range durations {
		totalDuration += d
	}
	count := float64(len(durations))
	meanNs := float64(totalDuration.Nanoseconds()) / count
	meanDuration := time.Duration(int64(meanNs))

	var sumSquares float64
	for _, d := range durations {
		diff := float64(d.Nanoseconds()) - meanNs
		sumSquares += diff * diff
	}
	stdDevDuration := time.Duration(int64(math.Sqrt(sumSquares / count)))

	fmt.Printf("\n=================== %s ===================\n", testName)
	fmt.Printf("Общее время залпа (Wall Time): %v\n", wallTime)
	fmt.Printf("Пропускная способность:         %.2f msg/sec\n", count/wallTime.Seconds())
	fmt.Printf("Mean (Среднее время 1 лога):    %v\n", meanDuration)
	fmt.Printf("StdDev (Отклонение):            %v\n", stdDevDuration)
	fmt.Println("=======================================================================")
}

func purgeQueue(conn *amqp.Connection) {
	ch, _ := conn.Channel()
	defer ch.Close()
	_, _ = ch.QueuePurge(queueName, false)
}
