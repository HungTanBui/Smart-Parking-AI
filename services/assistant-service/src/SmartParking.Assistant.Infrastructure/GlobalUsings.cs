// Namespace của chính layer này và các layer vòng trong (Dependency Rule: chỉ nhìn vào trong).
global using SmartParking.Assistant.Domain.Enums;
global using SmartParking.Assistant.Domain.ValueObjects;
global using SmartParking.Assistant.Application.Abstractions;
global using SmartParking.Assistant.Application.Abstractions.Backend;
global using SmartParking.Assistant.Application.Abstractions.Directions;
global using SmartParking.Assistant.Application.Abstractions.Speech;
global using SmartParking.Assistant.Application.Assistant;
global using SmartParking.Assistant.Application.Common;
global using SmartParking.Assistant.Application.Configuration;
global using SmartParking.Assistant.Application.DTOs;
global using SmartParking.Assistant.Application.Llm;
global using SmartParking.Assistant.Application.Prompts;
global using SmartParking.Assistant.Application.Speech;
global using SmartParking.Assistant.Application.Tools;
global using SmartParking.Assistant.Application.Tools.Account;
global using SmartParking.Assistant.Application.Tools.Directions;
global using SmartParking.Assistant.Application.Tools.ParkingLots;
global using SmartParking.Assistant.Application.Tools.Reservations;
global using SmartParking.Assistant.Application.Tools.Support;
global using SmartParking.Assistant.Infrastructure;
global using SmartParking.Assistant.Infrastructure.Backend.Mock;
global using SmartParking.Assistant.Infrastructure.Configuration;
global using SmartParking.Assistant.Infrastructure.Directions;
global using SmartParking.Assistant.Infrastructure.Llm;
global using SmartParking.Assistant.Infrastructure.Persistence;
global using SmartParking.Assistant.Infrastructure.Speech;

// Framework (class library không có implicit using của Web SDK).
global using Microsoft.Extensions.Logging;
