variable "localstack" {
  description = "true: cria tudo no LocalStack (laboratório, sem custo). false: cria na conta AWS das credenciais do ambiente."
  type        = bool
  default     = true
}

variable "localstack_url" {
  description = "Endereço do LocalStack."
  type        = string
  default     = "http://localhost:4566"
}

variable "regiao" {
  description = "Região da AWS."
  type        = string
  default     = "us-east-1"
}

variable "ambiente" {
  description = "Nome do ambiente (vai nas etiquetas): laboratorio, homologacao, producao."
  type        = string
  default     = "laboratorio"
}

variable "prefixo" {
  description = "Prefixo dos nomes. Um por sistema se dividirem a conta (ex.: sispro → sispro-ingestao)."
  type        = string
  default     = "aikit"

  validation {
    condition     = can(regex("^[a-z][a-z0-9-]{1,30}$", var.prefixo))
    error_message = "Use letras minúsculas, números e hífen (2 a 31 caracteres), começando por letra."
  }
}

variable "max_tentativas" {
  description = "Recebimentos antes de a mensagem ir para a fila de erros (redrive). Deve ser igual a AiKit:Ingest:MaxAttempts."
  type        = number
  default     = 3

  validation {
    condition     = var.max_tentativas >= 1 && var.max_tentativas <= 20
    error_message = "Entre 1 e 20."
  }
}

variable "visibilidade_segundos" {
  description = "Tempo que a mensagem fica invisível enquanto o worker processa. Precisa ser maior que a indexação mais lenta."
  type        = number
  default     = 300
}

variable "dias_erros" {
  description = "Dias que um pedido fica na fila de erros (o texto do documento vai junto: não guardar para sempre)."
  type        = number
  default     = 7

  validation {
    condition     = var.dias_erros >= 1 && var.dias_erros <= 14
    error_message = "O SQS guarda no máximo 14 dias."
  }
}

variable "email_alertas" {
  description = "E-mail que recebe o alerta de pedidos na fila de erros. Vazio: sem assinatura. É dado pessoal: passe em terraform.tfvars (fora do Git) ou TF_VAR_email_alertas."
  type        = string
  default     = ""
  sensitive   = true
}

variable "alarme" {
  description = "Cria o alarme do CloudWatch na fila de erros. Na AWS: true. No LocalStack 4.14.0 o CloudWatch falha no DescribeAlarms (InternalError), então o CI e o aikit.ps1 -Com aws usam false."
  type        = bool
  default     = true
}
